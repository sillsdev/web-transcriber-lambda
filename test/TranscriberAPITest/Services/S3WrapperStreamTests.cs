using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SIL.Transcriber.Services;
using System.IO.Compression;
using Xunit;

namespace TranscriberAPI.Tests.Services;

// S3WrapperStream reads every PTF import through S3 byte ranges. These run it against a fake S3 object.
public class S3WrapperStreamTests
{
    private const string Bucket = "bucket";
    private const string Key = "imports/test.ptf";
    private const int LocalBuffer = 8 * 1024 * 1024; // S3WrapperStream's local buffer

    // Serves byte ranges of an in-memory object like S3: inclusive end, clamped to the object.
    // Responses come back a little at a time, like a network stream.
    private sealed class FakeObject
    {
        public byte[] Data { get; }
        public List<(long start, long end)> Requests { get; } = [];
        public IAmazonS3 Client { get; }

        public FakeObject(byte[] data)
        {
            Data = data;
            Mock<IAmazonS3> s3 = new();
            s3.Setup(c => c.GetObjectMetadataAsync(Bucket, Key, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new GetObjectMetadataResponse { ContentLength = Data.Length });
            s3.Setup(c => c.GetObjectAsync(It.IsAny<GetObjectRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((GetObjectRequest r, CancellationToken _) =>
                {
                    Assert.Equal(Bucket, r.BucketName);
                    Assert.Equal(Key, r.Key);
                    long start = r.ByteRange.Start;
                    long end = Math.Min(r.ByteRange.End, Data.Length - 1);
                    Assert.True(start >= 0 && start < Data.Length, $"range {start}-{r.ByteRange.End} starts outside a {Data.Length} byte object");
                    Assert.True(end >= start, $"empty range {start}-{r.ByteRange.End}");
                    Requests.Add((start, end));
                    byte[] slice = Data[(int)start..(int)(end + 1)];
                    return new GetObjectResponse { ResponseStream = new TrickleStream(slice, 1000) };
                });
            Client = s3.Object;
        }

        public S3WrapperStream Open() => new(NullLogger<S3Service>.Instance, Client, Bucket, Key);
    }

    // returns at most maxRead bytes per Read
    private sealed class TrickleStream(byte[] data, int maxRead) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, maxRead));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static byte[] ReadExactly(Stream s, int count)
    {
        byte[] buffer = new byte[count];
        int read = 0;
        while (read < count)
        {
            int r = s.Read(buffer, read, count - read);
            if (r == 0)
                break;
            read += r;
        }
        return buffer[..read];
    }

    [Fact]
    public void ZipArchive_ReadsEveryEntryThroughRanges()
    {
        // a zip reader starts at the end (central directory), then seeks back to each entry
        Dictionary<string, byte[]> entries = new()
        {
            ["data/A_small.json"] = System.Text.Encoding.UTF8.GetBytes("{\"data\":[]}"),
            ["media/stored.wav"] = RandomBytes(3 * 1024 * 1024 + 17, 1),
            ["media/compressed.txt"] = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("verse text ", 200_000))),
            ["media/big.wav"] = RandomBytes(LocalBuffer + 123_457, 2),
        };
        using MemoryStream zip = new();
        using (ZipArchive write = new(zip, ZipArchiveMode.Create, true))
            foreach ((string name, byte[] bytes) in entries)
            {
                ZipArchiveEntry entry = write.CreateEntry(name, name.EndsWith(".txt") ? CompressionLevel.Optimal : CompressionLevel.NoCompression);
                using Stream s = entry.Open();
                s.Write(bytes);
            }
        FakeObject s3 = new(zip.ToArray());

        using ZipArchive read = new(s3.Open(), ZipArchiveMode.Read);
        Assert.Equal(entries.Count, read.Entries.Count);
        foreach (ZipArchiveEntry entry in read.Entries)
        {
            using MemoryStream got = new();
            using (Stream s = entry.Open())
                s.CopyTo(got);
            Assert.True(entries[entry.FullName].AsSpan().SequenceEqual(got.ToArray()), $"{entry.FullName} differs");
        }
    }

    [Fact]
    public void SequentialRead_ReturnsTheWholeObject()
    {
        // larger than the local buffer, so the window grows and refills several times
        FakeObject s3 = new(RandomBytes(2 * LocalBuffer + 5_000, 3));
        using S3WrapperStream stream = s3.Open();
        using MemoryStream got = new();
        stream.CopyTo(got);
        Assert.True(s3.Data.AsSpan().SequenceEqual(got.ToArray()));
        Assert.Equal(s3.Data.Length, stream.Position);
        // reads that continue from the last one grow the window instead of refetching small pieces
        Assert.True(s3.Requests.Count < 20, $"{s3.Requests.Count} requests");
    }

    [Fact]
    public void BackwardSeeks_ReturnTheRightBytes()
    {
        FakeObject s3 = new(RandomBytes(1_000_000, 4));
        using S3WrapperStream stream = s3.Open();
        foreach (long position in new long[] { 999_900, 500_000, 499_990, 10, 0, 750_123, 750_100 })
        {
            stream.Seek(position, SeekOrigin.Begin);
            byte[] got = ReadExactly(stream, 100);
            Assert.True(s3.Data.AsSpan((int)position, got.Length).SequenceEqual(got), $"at {position}");
            Assert.Equal(Math.Min(100, s3.Data.Length - position), got.Length);
        }
        stream.Seek(-22, SeekOrigin.End);
        Assert.True(s3.Data.AsSpan(s3.Data.Length - 22).SequenceEqual(ReadExactly(stream, 22)));
        stream.Seek(-50, SeekOrigin.Current);
        Assert.True(s3.Data.AsSpan(s3.Data.Length - 50, 10).SequenceEqual(ReadExactly(stream, 10)));
    }

    [Fact]
    public void ReadsAtOrPastTheEnd_AreClampedThenReturnZero()
    {
        FakeObject s3 = new(RandomBytes(300_000, 5));
        using S3WrapperStream stream = s3.Open();
        byte[] buffer = new byte[1000];

        stream.Position = s3.Data.Length - 10;
        Assert.Equal(10, stream.Read(buffer, 0, buffer.Length));
        Assert.True(s3.Data.AsSpan(s3.Data.Length - 10).SequenceEqual(buffer.AsSpan(0, 10)));
        Assert.Equal(0, stream.Read(buffer, 0, buffer.Length));

        stream.Seek(0, SeekOrigin.End);
        Assert.Equal(0, stream.Read(buffer, 0, buffer.Length));
        stream.Position = s3.Data.Length + 50;
        Assert.Equal(0, stream.Read(buffer, 0, buffer.Length));

        // a read bigger than the local buffer goes straight to S3 - also clamped at the end
        byte[] big = new byte[LocalBuffer + 1];
        stream.Position = s3.Data.Length - 7;
        Assert.Equal(7, stream.Read(big, 0, big.Length));
        Assert.Equal(0, stream.Read(big, 0, big.Length));
    }

    [Fact]
    public void ReadBiggerThanTheLocalBuffer_ReturnsAllTheBytes()
    {
        FakeObject s3 = new(RandomBytes(LocalBuffer + 2_000_000, 6));
        using S3WrapperStream stream = s3.Open();
        byte[] big = new byte[LocalBuffer + 1_000];
        stream.Position = 12_345;
        int read = stream.Read(big, 0, big.Length); // one S3 request, delivered in small pieces
        Assert.Equal(big.Length, read);
        Assert.True(s3.Data.AsSpan(12_345, big.Length).SequenceEqual(big));
        Assert.Equal(12_345 + big.Length, stream.Position);
    }
}
