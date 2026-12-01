using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Amazon.S3.Util;
using SIL.Transcriber.Models;
using SIL.Transcriber.Services.Contracts;
using SIL.Transcriber.Utility;
using System.Net;
using static SIL.Transcriber.Utility.EnvironmentHelpers;

namespace SIL.Transcriber.Services
{
    public class S3WrapperStream : Stream
    {
        readonly IAmazonS3 _s3;
        readonly string _bucket;
        readonly string _key;
        readonly long _length;
        private long _offset;
        protected ILogger<S3Service> Logger { get; set; }

        // Keep a local buffer to avoid many small round trips to S3
        // Typical sizes for byte-range requests are 8 MB or 16 MB.
        // (16KB meant thousands of requests to read one media entry out of a zip)
        readonly byte[] _localBuffer = new byte[1024 * 1024 * 8];
        // how much to fetch on the next refill: small for scattered reads (zip directory, small entries),
        // doubling while reads stay sequential (a big entry) up to the whole buffer
        const int MinWindow = 256 * 1024;
        int _window = MinWindow;
        long _localStart = 0;
        long _localLength = 0;

        public S3WrapperStream(ILogger<S3Service> logger, IAmazonS3 s3, string bucket, string key)
        {
            Logger = logger;
            _s3 = s3;
            _bucket = bucket;
            _key = key;
            _offset = 0;

            // Get the object size to enable Seek from end operations
            GetObjectMetadataResponse data = _s3.GetObjectMetadataAsync(bucket, key).Result;
            _length = data.ContentLength;
        }

        // A small stream that sequentially reads from an initial prefix stream
        // and then continues reading from the underlying stream. Disposing this
        // stream will dispose both parts.
        private class ConcatenatedStream(Stream prefix, Stream rest) : Stream
        {
            private readonly Stream _prefix = prefix ?? Stream.Null;
            private readonly Stream _rest = rest ?? Stream.Null;

            public override bool CanRead => _prefix.CanRead || _rest.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_prefix != null && _prefix.Position < _prefix.Length)
                {
                    int r = _prefix.Read(buffer, offset, count);
                    if (r > 0)
                        return r;
                }
                return _rest.Read(buffer, offset, count);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_prefix != null && _prefix.Position < _prefix.Length)
                {
                    int r = await _prefix.ReadAsync(buffer, cancellationToken);
                    if (r > 0)
                        return r;
                }
                return await _rest.ReadAsync(buffer, cancellationToken);
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    try
                    { _prefix.Dispose(); }
                    catch { }
                    try
                    { _rest.Dispose(); }
                    catch { }
                }
                base.Dispose(disposing);
            }
        }

        // Implementations of Stream's properties
        public override bool CanSeek => true;
        public override bool CanRead => true;
        public override long Length => _length;
        public override long Position { get => _offset; set => _offset = value; }

        // Seek simply moves our current pointer around
        public override long Seek(long offset, SeekOrigin origin)
        {
            switch (origin)
            {
                case SeekOrigin.Begin:
                    _offset = offset;
                    break;
                case SeekOrigin.End:
                    _offset = _length + offset;
                    break;
                case SeekOrigin.Current:
                    _offset += offset;
                    break;
            }
            return _offset;
        }

        // Turn reads into S3 calls
        public override int Read(byte[] buffer, int offset, int count)
        {
            //Logger.LogInformation("S3WrapperStream Read from {o} len {c} bufstart {ls} buflen {lc}", _offset, count, _localStart, _localLength);

            if (count > _localBuffer.Length)
            {
                if (_offset >= _length)
                    return 0;
                count = (int)Math.Min(count, _length - _offset);
                // A big read goes directly to S3
                GetObjectRequest req = new()
                {
                    BucketName = _bucket,
                    Key = _key,
                    ByteRange = new ByteRange(_offset, _offset + count - 1),
                };
                //Logger.LogInformation("S3WrapperStream Big Read {o} {s}", _offset, offset);

                using GetObjectResponse resp = _s3.GetObjectAsync(req).Result;
                int read = 0;
                while (read < count)
                {
                    int r = resp.ResponseStream.ReadAsync(buffer, offset + read, count - read).Result;
                    if (r == 0)
                        break; //end of the object
                    read += r;
                }
                _offset += read;
                return read;
            }
            else
            {
                // never read past the end of the object
                if (_offset >= _length)
                    return 0;
                count = (int)Math.Min(count, _length - _offset);
                // Otherwise, the read is small enough to fit in our local buffer
                if (_offset < _localStart || (_offset + count) > _localStart + _localLength)
                {
                    // A request for data outside of our buffer came in, fill the buffer.
                    bool sequential = _localLength > 0 && _offset >= _localStart && _offset <= _localStart + _localLength;
                    _window = sequential ? Math.Min(_window * 2, _localBuffer.Length) : MinWindow;
                    int window = Math.Max(_window, count);
                    // Reading backwards (zip readers walk back from the end) - put the window before the offset
                    long start = _offset < _localStart && _localLength > 0
                        ? Math.Max(0, _offset + count - window)
                        : _offset;
                    long end = Math.Min(_length - 1, start + window - 1);
                    GetObjectRequest req = new ()
                    {
                        BucketName = _bucket,
                        Key = _key,
                        ByteRange = new ByteRange(start, end),
                    };
                    using GetObjectResponse resp = _s3.GetObjectAsync(req).Result;
                    int wanted = (int)(end - start + 1);
                    int read = 0;
                    // a network stream can return less than asked for - keep reading until the range is in the buffer
                    while (read < wanted)
                    {
                        int r = resp.ResponseStream.ReadAsync(_localBuffer, read, wanted - read).Result;
                        if (r == 0)
                            break;
                        read += r;
                    }
                    _localStart = start;
                    _localLength = read;
                    if (_offset + count > _localStart + _localLength)
                        count = (int)Math.Max(0, _localStart + _localLength - _offset);
                }
                // The data is in our buffer, pull out the correct data and return it
                Buffer.BlockCopy(_localBuffer, (int)(_offset - _localStart), buffer, offset, count);
                _offset += count;
                return count;
            }
        }

        // No need to implement write methods
        public override bool CanWrite => false;
        public override void Flush() { throw new NotImplementedException(); }
        public override void SetLength(long value) { throw new NotImplementedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotImplementedException(); }
    }

    public class S3Service(IAmazonS3 client, ILoggerFactory loggerFactory) : IS3Service
    {
        private readonly string USERFILES_BUCKET = GetVarOrThrow("SIL_TR_USERFILES_BUCKET");

        private readonly IAmazonS3 _client = client;
        protected ILogger<S3Service> Logger { get; set; } = loggerFactory.CreateLogger<S3Service>();

        private static string ProperFolder(string folder)
        {
            //what else should be checked here?
            if (folder?.Length > 0 && folder.LastIndexOf('/') != folder.Length - 1)
                folder += "/";
            return folder ?? "";
        }

        private static S3Response S3Response(
            string message,
            HttpStatusCode code,
            Stream? fileStream = null,
            string contentType = ""
        )
        {
            return new S3Response
            {
                Message = message,
                Status = code,
                FileStream = fileStream,
                ContentType = contentType,
            };
        }
        /*
        private long GetFileSize(string key)
        {
            // Get the object size to enable Seek from end operations
            GetObjectMetadataResponse data = GetFileData(key);
            return data.ContentLength;
        }
        */
        private GetObjectMetadataResponse GetFileData(string key)
        {
            GetObjectMetadataResponse data = _client.GetObjectMetadataAsync(USERFILES_BUCKET, key).Result;
            return data;
        }
        public async Task<bool> FileExistsAsync(string fileName, string folder = "",
            string bucket = "")
        {
            try
            {
                fileName = ProperFolder(folder) + fileName;
                ListObjectsResponse response = await _client.ListObjectsAsync(
                    bucket == "" ? USERFILES_BUCKET : bucket,
                    fileName
                );
                //ListObjects uses the passed in filename as a prefix ie. filename*, so check if we have an exact match
                if (response.HttpStatusCode == HttpStatusCode.OK)
                {
                    for (int o = 0; o < (response.S3Objects?.Count ?? 0); o++)
                    {
                        if (response.S3Objects?[o].Key == fileName)
                            return true;
                    }
                }
                else
                {
                    Console.WriteLine("FileExistsAsync error:" + response.HttpStatusCode.ToString());
                    return false;
                }
                return false;
            }
            catch (Exception e)
            {
                Logger.LogWarning(e, "FileExistsAsync {file}", fileName);
                return false;
            }
        }
        public async Task<string> GetFilename(string folder, string filename, bool overwrite = false, string suffix = "")
        {
            filename = FileName.S3ObjectName(filename);
            string ext = Path.GetExtension(filename)??"";
            string newfilename = Path.GetFileNameWithoutExtension(filename) +suffix + ext;
            return !overwrite && await FileExistsAsync(newfilename, folder)
                 ? Path.GetFileNameWithoutExtension(filename)
                     + "__"
                     + Guid.NewGuid()
                     + suffix
                     + ext
                 : newfilename;
        }

        public async Task<S3Response> CreateBucketAsync(string bucketName)
        {
            try
            {
                if (await AmazonS3Util.DoesS3BucketExistV2Async(_client, bucketName) == false)
                {
                    PutBucketRequest putBucketRequest =
                        new() { BucketName = bucketName, UseClientRegion = true };
                    PutBucketResponse response = await _client.PutBucketAsync(putBucketRequest);
                    return S3Response(response.ResponseMetadata.RequestId, response.HttpStatusCode);
                }
                else
                    return S3Response(
                        "The requested bucket name is not available. The bucket namespace is shared by all users of the system. Please select a different name and try again.",
                        HttpStatusCode.Conflict
                    );
            }
            catch (AmazonS3Exception e)
            {
                return S3Response(e.Message, e.StatusCode);
            }
            catch (Exception e)
            {
                return S3Response(e.Message, HttpStatusCode.InternalServerError);
            }
        }
        public async Task<S3Response> MakePublic(string fileName, string folder = "", string bucket = "")
        {
            try
            {
                PutObjectAclRequest request = new()
                {
                    BucketName = bucket == "" ? USERFILES_BUCKET : bucket,
                    Key = ProperFolder(folder) + fileName,
                    ACL = S3CannedACL.PublicRead,
                };
                PutObjectAclResponse response = await _client.PutObjectAclAsync(request);
                return S3Response("", response.HttpStatusCode);
            }
            catch (AmazonS3Exception e)
            {
                return S3Response(e.Message, e.StatusCode);
            }
            catch (Exception e)
            {
                return S3Response(e.Message, HttpStatusCode.InternalServerError);
            }
        }
        public async Task<S3Response> BucketOwner(string fileName, string folder = "", string bucket = "")
        {
            try
            {
                PutObjectAclRequest request = new()
                {
                    BucketName = bucket == "" ? USERFILES_BUCKET : bucket,
                    Key = ProperFolder(folder) + fileName,
                    ACL = S3CannedACL.BucketOwnerFullControl,
                };
                using AmazonS3Client s3Client = new (GetVarOrThrow("SIL_TR_AWS_KEY"), GetVarOrThrow("SIL_TR_AWS_SECRET"));
                PutObjectAclResponse response = await s3Client.PutObjectAclAsync(request);
                return S3Response("", response.HttpStatusCode);
            }
            catch (AmazonS3Exception e)
            {
                return S3Response(e.Message, e.StatusCode);
            }
            catch (Exception e)
            {
                return S3Response(e.Message, HttpStatusCode.InternalServerError);
            }
        }
        private string SignedUrl(string key, HttpVerb action, string mimetype, string bucket = "", string accesskey = "", string secret = "")
        {
            AmazonS3Client s3Client = accesskey != "" ? new (accesskey, secret) : new();

            GetPreSignedUrlRequest request =
                new()
                {
                    BucketName = bucket == "" ? USERFILES_BUCKET : bucket,
                    Key = key,
                    Verb = action,
                    Expires = DateTime.Now.AddMinutes(25),
                };
            if (mimetype.Length > 0)
                request.ContentType = mimetype;

            try
            {
                return s3Client.GetPreSignedURL(request);
            }
            catch (WebException e)
            {
                Console.Write(e.Status);
                throw;
            }
        }

        public S3Response SignedUrlForGet(string fileName, string folder, string contentType)
        {
            try
            {
                return S3Response(
                    fileName == "" ? "" : SignedUrl(ProperFolder(folder) + fileName, HttpVerb.GET, ""),
                    HttpStatusCode.OK
                );
            }
            catch (AmazonS3Exception e)
            {
                return S3Response(e.Message, e.StatusCode);
            }
            catch (Exception e)
            {
                return S3Response(e.Message, HttpStatusCode.InternalServerError);
            }
        }
        public S3Response SignedUrlForPut(string fileName, string folder, string contentType, string bucket = "", string accesskey = "", string secret = "")
        {
            try
            {
                string url = SignedUrl(ProperFolder(folder) + fileName, HttpVerb.PUT, contentType, bucket, accesskey, secret);
                return S3Response(url, HttpStatusCode.OK);
            }
            catch (AmazonS3Exception e)
            {
                return S3Response(e.Message, e.StatusCode);
            }
            catch (Exception e)
            {
                return S3Response(e.Message, HttpStatusCode.InternalServerError);
            }
        }
        public async Task<MultipartInitiateResponse> InitiateMultipartUploadAsync(string key, string contentType, int parts, string folder, bool aerobucket)
        {
            string fullKey = ProperFolder(folder) + key;
            InitiateMultipartUploadRequest initiateRequest = new()
            {
                BucketName = aerobucket ? GetVarOrThrow("SIL_TR_AERO_BUCKET") : USERFILES_BUCKET,
                Key = fullKey,
                ContentType = contentType,
            };
            InitiateMultipartUploadResponse initiateResponse = await _client.InitiateMultipartUploadAsync(initiateRequest);
            string uploadId = initiateResponse.UploadId;

            AmazonS3Client s3Client = new();
            List<string> presignedUrls = [];
            for (int i = 1; i <= parts; i++)
            {
                GetPreSignedUrlRequest request = new()
                {
                    BucketName = USERFILES_BUCKET,
                    Key = fullKey,
                    Verb = HttpVerb.PUT,
                    Expires = DateTime.Now.AddMinutes(25),
                    UploadId = uploadId,
                    PartNumber = i,
                };
                presignedUrls.Add(s3Client.GetPreSignedURL(request));
            }
            return new MultipartInitiateResponse
            {
                UploadId = uploadId,
                Key = fullKey,
                Filename = key,
                Folder = folder,
                Parts = presignedUrls,
            };
        }
        public async Task<Fileresponse> ReplaceMultipartPartAsync(string uploadId, int part, string key, string folder = "")
        {
            AmazonS3Client s3Client = new();
            string fullKey = ProperFolder(folder) + key;
            GetPreSignedUrlRequest request = new()
            {
                BucketName = USERFILES_BUCKET,
                Key = fullKey,
                Verb = HttpVerb.PUT,
                Expires = DateTime.Now.AddMinutes(25),
                UploadId = uploadId,
                PartNumber = part,
            };
            string url = s3Client.GetPreSignedURL(request);

            return new Fileresponse
            {
                Message = key,
                FileURL = url,
                Status = HttpStatusCode.OK,
            };
        }
        public async Task<Fileresponse> CompleteMultipartUploadAsync(string key, string uploadId, List<MultipartPartETag> parts)
        {
            try
            {
                CompleteMultipartUploadRequest request = new()
                {
                    BucketName = USERFILES_BUCKET,
                    Key = key,
                    UploadId = uploadId,
                    PartETags = [.. parts.Select(p => new PartETag(p.PartNumber, p.ETag))],
                };
                CompleteMultipartUploadResponse response = await _client.CompleteMultipartUploadAsync(request);
                return new Fileresponse
                {
                    Message = key,
                    FileURL = response.Location,
                    Status = response.HttpStatusCode,
                };
            }
            catch (AmazonS3Exception e)
            {
                return new Fileresponse { Message = e.Message, Status = e.StatusCode };
            }
            catch (Exception e)
            {
                return new Fileresponse { Message = e.Message, Status = HttpStatusCode.InternalServerError };
            }
        }
        public async Task<Fileresponse> AbortMultipartUploadAsync(string key, string uploadId)
        {
            try
            {
                AbortMultipartUploadRequest request = new()
                {
                    BucketName = USERFILES_BUCKET,
                    Key = key,
                    UploadId = uploadId,
                };
                AbortMultipartUploadResponse response = await _client.AbortMultipartUploadAsync(request);
                return new Fileresponse { Message = key, Status = response.HttpStatusCode };
            }
            catch (AmazonS3Exception e)
            {
                return new Fileresponse { Message = e.Message, Status = e.StatusCode };
            }
            catch (Exception e)
            {
                return new Fileresponse { Message = e.Message, Status = HttpStatusCode.InternalServerError };
            }
        }
        public string GetPublicUrl(string fileName, string folder = "", string bucket = "")
        {
            return $"https://{(bucket == "" ? USERFILES_BUCKET : bucket)}.s3.amazonaws.com/{ProperFolder(folder)}{fileName}";

        }


        public async Task<HttpStatusCode> CopyS3FileAsync(string sourceFileUrl, string destinationBucket, string folder, string file)
        {
            // Parse source bucket and key from the URL
            Uri uri = new (sourceFileUrl);
            string sourceBucket, sourceKey;
            if (uri.Scheme != "s3")
            {
                sourceBucket = uri.Host.Split('.')[0];
                sourceKey = uri.LocalPath.TrimStart('/');
            }
            else
            {
                // For https://s3.amazonaws.com/bucket/key or similar
                string[] segments = uri.AbsolutePath.TrimStart('/').Split('/', 2);
                sourceBucket = segments[0];
                sourceKey = segments[1];
            }

            using AmazonS3Client s3Client = new (GetVarOrThrow("SIL_TR_AWS_KEY"), GetVarOrThrow("SIL_TR_AWS_SECRET"));

            CopyObjectRequest copyRequest = new()
            {
                SourceBucket = sourceBucket,
                SourceKey = sourceKey,
                DestinationBucket = destinationBucket,
                DestinationKey = $"{folder}/{file}",
                CannedACL =  S3CannedACL.BucketOwnerFullControl

            };
            try
            {
                CopyObjectResponse response = await s3Client.CopyObjectAsync(copyRequest);
                return response.HttpStatusCode;
            }
            catch (Exception ex)
            {
                Logger.LogError("Error copying S3 file: {message}", ex.Message);
                throw;
            }
        }
        public async Task<HttpStatusCode> CopyS3FileAsync(string sourceFileUrl, string folder, string file)
        {
            return await CopyS3FileAsync(sourceFileUrl, USERFILES_BUCKET, folder, file);
        }

        public async Task<S3Response> UploadFileAsync(
                Stream stream,
                bool overwriteifExists,
                string fileName,
                string folder = "",
                string bucket = ""
            )
        {
            try
            {
                if (overwriteifExists && await FileExistsAsync(fileName, folder, bucket))
                {
                    _ = await RemoveFile(fileName, folder, bucket);
                }

                string destBucket = bucket == "" ? USERFILES_BUCKET : bucket;
                string destKey = ProperFolder(folder) + fileName;

                // TransferUtility may attempt to read Stream.Length which is not
                // supported by some streams (e.g., HttpClient response streams).
                // If Length is not available or stream is not seekable, use multipart upload
                bool needTempFile = false;
                try
                {
                    // Accessing Length may throw NotSupportedException
                    _ = stream.Length;
                }
                catch
                {
                    needTempFile = true;
                }

                if (needTempFile || !stream.CanSeek)
                {
                    if (stream.CanSeek)
                        stream.Position = 0;
                    await UploadStreamMultipartAsync(stream, destBucket, destKey);
                }
                else
                {
                    if (stream.CanSeek)
                        stream.Position = 0;
                    TransferUtility fileTransferUtility = new(_client);
                    TransferUtilityUploadRequest uploadRequest = new()
                    {
                        InputStream = stream,
                        BucketName = destBucket,
                        Key = destKey,
                        AutoCloseStream = false
                    };
                    await fileTransferUtility.UploadAsync(uploadRequest);
                }

                return new S3Response
                {
                    Message = fileName,
                    Status = HttpStatusCode.OK,
                    FileURL = GetPublicUrl(fileName, folder, bucket)
                };
            }
            catch (AmazonS3Exception e)
            {
                Logger.LogError("UploadFileAsync Error {message} {code} {inner}", e.Message, e.ErrorCode, e.InnerException?.Message);
                return S3Response(e.Message, e.StatusCode);
            }
            catch (Exception e)
            {
                return S3Response(e.Message, HttpStatusCode.InternalServerError);
            }
        }

        private async Task<bool> UploadStreamMultipartAsync(Stream stream, string bucket, string key)
        {
            const int partSize = 8 * 1024 * 1024; // 8MB
            InitiateMultipartUploadResponse initiateResponse = await _client.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest
                {
                    BucketName = bucket,
                    Key = key,
                }
            );

            string uploadId = initiateResponse.UploadId;
            List<PartETag> partETags = [];
            byte[] buffer = new byte[partSize];
            int partNumber = 1;

            try
            {
                while (true)
                {
                    int bytesReadTotal = 0;
                    while (bytesReadTotal < partSize)
                    {
                        int bytesRead = await stream.ReadAsync(buffer.AsMemory(bytesReadTotal, partSize - bytesReadTotal));
                        if (bytesRead == 0)
                            break;
                        bytesReadTotal += bytesRead;
                    }

                    if (bytesReadTotal == 0)
                        break;

                    using MemoryStream partStream = new(buffer, 0, bytesReadTotal, writable: false);
                    UploadPartResponse uploadPartResponse = await _client.UploadPartAsync(
                        new UploadPartRequest
                        {
                            BucketName = bucket,
                            Key = key,
                            UploadId = uploadId,
                            PartNumber = partNumber,
                            PartSize = bytesReadTotal,
                            InputStream = partStream,
                        }
                    );

                    partETags.Add(new PartETag(partNumber, uploadPartResponse.ETag));
                    partNumber++;
                }

                if (partETags.Count == 0)
                {
                    await _client.AbortMultipartUploadAsync(
                        new AbortMultipartUploadRequest
                        {
                            BucketName = bucket,
                            Key = key,
                            UploadId = uploadId,
                        }
                    );
                    return false;
                }

                await _client.CompleteMultipartUploadAsync(
                    new CompleteMultipartUploadRequest
                    {
                        BucketName = bucket,
                        Key = key,
                        UploadId = uploadId,
                        PartETags = partETags,
                    }
                );
                return true;
            }
            catch
            {
                try
                {
                    await _client.AbortMultipartUploadAsync(
                        new AbortMultipartUploadRequest
                        {
                            BucketName = bucket,
                            Key = key,
                            UploadId = uploadId,
                        }
                    );
                }
                catch { }
                throw;
            }
        }

        public async Task<S3Response> RemoveFile(string fileName, string folder = "", string bucket = "")
        {
            //var client = new AmazonS3Client(accessKey, accessSecret, Amazon.RegionEndpoint.EUCentral1);
            try
            {
                //check if it exists
                //check if file with metadata OriginalFileName = fileName exists
                DeleteObjectRequest request =
                    new()
                    {
                        BucketName = bucket == "" ? USERFILES_BUCKET : bucket,
                        Key = ProperFolder(folder) + fileName,
                    };

                DeleteObjectResponse response = await _client.DeleteObjectAsync(request);
                return S3Response(fileName, response.HttpStatusCode);
            }
            catch (AmazonS3Exception e)
            {
                return S3Response(e.Message, e.StatusCode);
            }
            catch (Exception e)
            {
                return S3Response(e.Message, HttpStatusCode.InternalServerError);
            }
        }
        public async Task<S3Response> CopyFile(string fileName,
                                               string newFileName,
                                               string folder = "",
                                               string newFolder = "")
        {
            try
            {
                CopyObjectRequest copyRequest = new()
                {
                    SourceBucket = USERFILES_BUCKET,
                    SourceKey = ProperFolder(folder) + fileName,
                    DestinationBucket = USERFILES_BUCKET,
                    DestinationKey = ProperFolder(newFolder) + newFileName,
                };
                try
                {
                    CopyObjectResponse response = await _client.CopyObjectAsync(copyRequest);
                    return S3Response(newFileName, response.HttpStatusCode);
                }
                catch (AmazonS3Exception e) when (
                    string.Equals(e.ErrorCode, "RequestHeaderSectionTooLarge", StringComparison.OrdinalIgnoreCase)
                    || (e.Message?.Contains("header section", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    // ponytail: S3 8KB header cap; REPLACE drops source user-metadata so the copy request fits
                    copyRequest.MetadataDirective = S3MetadataDirective.REPLACE;
                    CopyObjectResponse response = await _client.CopyObjectAsync(copyRequest);
                    return S3Response(newFileName, response.HttpStatusCode);
                }
            }
            catch (AmazonS3Exception e)
            {
                return S3Response(e.Message, e.StatusCode);
            }
            catch (Exception e)
            {
                return S3Response(e.Message, HttpStatusCode.InternalServerError);
            }
        }

        public async Task<S3Response> RenameFile(
            string fileName,
            string newFileName,
            string folder = ""
        )
        {
            try
            {
                S3Response s3response = await CopyFile(fileName, newFileName, folder, folder);
                if (s3response.Status == HttpStatusCode.OK)
                    _ = RemoveFile(fileName, folder);
                return S3Response(newFileName, s3response.Status);
            }
            catch (AmazonS3Exception e)
            {
                return S3Response(e.Message, e.StatusCode);
            }
            catch (Exception e)
            {
                return S3Response(e.Message, HttpStatusCode.InternalServerError);
            }
        }

        public async Task<S3Response> ListObjectsAsync(string folder = "")
        {
            try
            {
                // List the objects in this bucket.
                string list = "";
                ListObjectsResponse response = await _client.ListObjectsAsync(
                    USERFILES_BUCKET,
                    ProperFolder(folder)
                );
                if (response.HttpStatusCode == HttpStatusCode.OK)
                {
                    list = "[";
                    for (int o = 0; o < (response.S3Objects?.Count ?? 0); o++)
                    {
                        list += string.Format(
                            "{{\"Key\":\"{0}\",\"Size\":\"{1}\",\"LastModified\":\"{2}\"}},",
                            response.S3Objects?[o].Key,
                            response.S3Objects?[o].Size,
                            response.S3Objects?[o].LastModified
                        );
                    }
                    list += "]";
                }
                return S3Response(list, response.HttpStatusCode, null, "application/json");
            }
            catch (AmazonS3Exception e)
            {
                return S3Response(e.Message, e.StatusCode);
            }
            catch (Exception e)
            {
                return S3Response(e.Message, HttpStatusCode.InternalServerError);
            }
        }
        public async Task<S3Response> ReadObjectDataAsync(string fileName, string folder = "", bool forWrite = false, bool rangeRead = false)
        {
            try
            {
                const long limit = 1024*1024*512; //512MB;
                string key = ProperFolder(folder) + fileName;
                GetObjectMetadataResponse filedata = GetFileData(key);

                Stream stream;
                //decide if I need to wrap the stream in a S3WrapperStream
                //rangeRead: read on demand with S3 byte ranges (ex. a zip where we only need some entries) instead of downloading it all
                if (!forWrite && (rangeRead || filedata.ContentLength > limit))
                    stream = new S3WrapperStream(Logger, _client, USERFILES_BUCKET, key);
                else
                {
                    stream = new MemoryStream();
                    //read it into memory
                    GetObjectRequest request =
                        new() { BucketName = USERFILES_BUCKET, Key = key };
                    GetObjectResponse response = await _client.GetObjectAsync(request);
                    await response.ResponseStream.CopyToAsync(stream);
                }
                stream.Position = 0;
                return S3Response(
                        filedata.LastModified?.ToString() ?? "",
                        HttpStatusCode.OK,
                        stream,
                        filedata.Headers["ContentType"]);
            }
            catch (AmazonS3Exception e)
            {
                return S3Response(e.Message, e.StatusCode);
            }
            catch (Exception e)
            {
                return S3Response(e.Message, HttpStatusCode.InternalServerError);
            }
        }
    }
}
