using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Services.Contracts;
using System.Net.Http.Headers;
using static SIL.Transcriber.Utility.EnvironmentHelpers;

namespace SIL.Transcriber.Services;

public class AeroService(
       IHttpContextAccessor httpContextAccessor,
       AppDbContextResolver contextResolver,
       ILoggerFactory loggerFactory,
       IS3Service s3service) : BaseResourceService(contextResolver, s3service)
{
    readonly private HttpContext? HttpContext = httpContextAccessor.HttpContext;
    readonly private string Domain = GetVarOrThrow("SIL_TR_AERO_DOMAIN");
    readonly private string Bucket = GetVarOrThrow("SIL_TR_AERO_BUCKET");
    readonly private IS3Service s3Service = s3service;
    private const  string AERO_FOLDER = "input_files";
    private const string NOISE_REMOVAL = "v2/noise-removals";
    private const string VOICE_CONVERSION = "v2/voice-conversions";
    private const string AUDIO_INFILLING = "v2/audio-infillings";
    private const string TRANSCRIPTION = "v2/transcriptions";
    // Aero v2: the dedicated phonetic-transcriptions endpoint was removed (now 404).
    // Phonetic transcription is requested via method="phonetic" on the transcriptions endpoint.
    private const string LANGUAGES = "v2/transcriptions/languages";
    private const string RECOMMENDATIONS = "v2/language-recommendations";

    private ILogger Logger { get; set; } = loggerFactory.CreateLogger("AeroService");

    private async Task<string> GetToken()
    {
        using HttpClient httpClient = new();
        using MultipartFormDataContent content = new()
        {
            // Add username and password as string content
            { new StringContent("user_apm"), "username" },
            { new StringContent(GetVarOrThrow("SIL_TR_AERO_PASSWORD")), "password" }
        };
        HttpResponseMessage response = await httpClient.PostAsync($"{Domain}/token", content);
        string responseBody = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            Logger.LogError("Aero authentication failed: {Status} {Reason} - {Body}", response.StatusCode, response.ReasonPhrase, responseBody);
            throw new AeroApiException(AeroApiException.AuthFailed, $"Aero authentication failed: {(int)response.StatusCode} {response.ReasonPhrase}: {responseBody}", response.StatusCode);
        }
        dynamic? x = JsonConvert.DeserializeObject(responseBody);
        return x?["access_token"] ?? "";
    }
    private async Task<HttpClient> Httpclient()
    {
        string token = await GetToken();
        HttpClient client = new ();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
    private static byte[] ConvertStreamToByteArray(Stream stream)
    {
        using MemoryStream memoryStream = new();
        stream.CopyTo(memoryStream);
        return memoryStream.ToArray();
    }

    private static JArray BuildClipArray(IEnumerable<string> s3paths, float[]? timing = null)
    {
        JArray clips = [];
        foreach (string s3path in s3paths)
        {
            JObject clip = new()
            {
                ["s3_path"] = s3path
            };

            if (timing != null && timing.Length > 0)
            {
                JArray timestamps = [.. timing];
                clip["timestamps"] = timestamps;
            }

            clips.Add(clip);
        }

        return clips;
    }

    // multipart/form-data helpers removed — API now accepts JSON-only inputs

    private async Task<string?> GetResult(string api, HttpContent? content, string result)
    {
        //Logger.LogDebug("GetResult {Api}", api);
        using HttpClient httpClient = await Httpclient();
        HttpResponseMessage response = await httpClient.PostAsync(new Uri(api), content);
        string responseBody = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            //Logger.LogError("Aero API error [{Api}]: {Status} {Reason} - {Body}", api, response.StatusCode, response.ReasonPhrase, responseBody);
            throw AeroApiException.FromResponse(response.StatusCode, responseBody, $"Aero API returned {(int)response.StatusCode} {response.ReasonPhrase}");
        }
        dynamic? x = JsonConvert.DeserializeObject(responseBody);
        string? ret = x?[result]?.ToString();
        return ret;
    }

    //if small enough to fit in the request
    public async Task<string?> NoiseRemoval(string base64data, string filename)
    {
        // Build JSON payload per new NoiseRemoval API (JSON-only)
        var payload = new
        {
            audio_base64 = base64data,
            audio_format = GetAudioFormatFromFilename(filename),
            s3_upload = true,
            method = "sam",
            prompt = "speech",
            quality = "high"
        };
        string json = JsonConvert.SerializeObject(payload);
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        return await GetResult($"{Domain}/{NOISE_REMOVAL}", content, "task_id");
    }

    //not small enough to fit in the request - send an s3 file that has been put in aero input_files
    public async Task<string?> NoiseRemoval(string fileName)
    {
        await S3service.BucketOwner(fileName, AERO_FOLDER, Bucket);
        // Build JSON payload with s3_path per new NoiseRemoval API
        var payload = new
        {
            s3_path = $"s3://{Bucket}/{AERO_FOLDER}/{fileName}",
            s3_upload = true,
            method = "sam",
            prompt = "speech",
            quality = "standard"
        };
        string json = JsonConvert.SerializeObject(payload);
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        return await GetResult($"{Domain}/{NOISE_REMOVAL}", content, "task_id");
    }


    public async Task<TaskStatusEnvelope> NoiseRemovalStatus(string taskId)
    {
        return await GetStatus(NOISE_REMOVAL, taskId);
    }
    public async Task<AudioTaskStatusResponse> NoiseRemovalStatus(string taskId, string outputFile, string outputFolder)
    {
        return await AudioTaskStatus(await NoiseRemovalStatus(taskId), "Noise removal", outputFile, outputFolder);
    }
    public record TaskStatusEnvelope(string Task_id, string State, JToken? Result, JToken? Progress, JToken? Error);

    /// <summary>
    /// Build the status of an audio task (noise removal, voice conversion, infilling) from Aero's
    /// envelope. While the task runs, the state and progress are passed through. Once it succeeds,
    /// the audio is copied to outputFolder/outputFile and Uploaded is set; the controller adds the link.
    /// </summary>
    private async Task<AudioTaskStatusResponse> AudioTaskStatus(TaskStatusEnvelope env, string label, string outputFile, string outputFolder)
    {
        AudioTaskStatusResponse status = new(env.Task_id, env.State, ParseProgress(env.Progress), AeroErrorText(env.Error), null);
        if (!string.Equals(env.State, "SUCCESS", StringComparison.OrdinalIgnoreCase))
            return status;

        string? audioUrl = env.Result?["audio_url"]?.ToString()
            ?? env.Result?["presigned_audio_url"]?.ToString()
            ?? env.Result?["url"]?.ToString();

        if (string.IsNullOrWhiteSpace(audioUrl))
        {
            Logger.LogError("{Label} result missing audio URL [{TaskId}]: {Json}", label, env.Task_id, env.Result);
            throw new AeroApiException(AeroApiException.NoAudio, $"{label} finished without returning audio.");
        }

        await FetchAndUploadAsync(audioUrl, outputFile, outputFolder);
        return status with { Uploaded = true };
    }

    private static TranscriptionProgress? ParseProgress(JToken? progress)
    {
        if (progress is not JObject obj)
            return null;
        int? completed = obj["completed"]?.Type == JTokenType.Integer ? obj["completed"]!.Value<int>() : null;
        int? total = obj["total"]?.Type == JTokenType.Integer ? obj["total"]!.Value<int>() : null;
        return completed == null && total == null ? null : new TranscriptionProgress(completed ?? 0, total ?? 0);
    }

    private static string? AeroErrorText(JToken? error)
    {
        if (error == null || error.Type == JTokenType.Null)
            return null;
        if (error is JObject obj && obj["message"] != null)
            return obj["message"]!.ToString();
        string text = error.ToString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private async Task<TaskStatusEnvelope> GetStatus(string service, string TaskId)
    {
        using HttpClient httpClient = await Httpclient();
        string url = $"{Domain}/{service}/{TaskId}";
        HttpResponseMessage response = await httpClient.GetAsync(url);
        string body = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            Logger.LogError("Aero status check failed [{Service}/{TaskId}]: {Status} {Reason} - {Body}",
               service, TaskId, response.StatusCode, response.ReasonPhrase, body);
            throw AeroApiException.FromResponse(response.StatusCode, body, $"Aero status check for '{service}' returned {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            Logger.LogWarning("Aero status response empty [{Service}/{TaskId}]", service, TaskId);
            // Return an envelope with empty fields and PENDING state
            return new TaskStatusEnvelope(TaskId, "PENDING", null, null, null);
        }

        try
        {
            JObject json = JObject.Parse(body);
            string? state = json["state"]?.ToString();

            if (string.Equals(state, "FAILURE", StringComparison.OrdinalIgnoreCase))
            {
                string? err = json["error"]?["message"]?.ToString() ?? body;
                Logger.LogError("Aero task failed [{Service}/{TaskId}]: {Body}", service, TaskId, body);
                // No status: controllers report it as a 500. Clients look for the "Aero task failed" prefix.
                throw new AeroApiException(AeroApiException.TaskFailed, $"Aero task failed: {err}");
            }

            JToken? result = json["result"] as JToken;
            JToken? progress = json["progress"] as JToken;
            JToken? error = json["error"] as JToken;
            TaskStatusEnvelope env =  new (json["task_id"]?.ToString() ?? TaskId, state ?? "PENDING", result, progress, error);
            return env;
        }
        catch (JsonException ex)
        {
            Logger.LogError(ex, "Aero status response was not valid JSON [{Service}/{TaskId}]: {Body}", service, TaskId, body);
            throw;
        }
    }
    private static string GetFileName(string sourceUrl)
    {
        Uri uri = new (sourceUrl);
        return Path.GetFileName(uri.LocalPath);
    }
    private static string GetAudioFormatFromFilename(string filename)
    {
        string ext = Path.GetExtension(filename)?.ToLowerInvariant() ?? "";
        return ext switch
        {
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".m4a" => "audio/mp4",
            ".flac" => "audio/flac",
            _ => "application/octet-stream",
        };
    }
    // Wrap the response stream so disposing the returned Stream will also
    // dispose the HttpResponseMessage and HttpClient that created it.
    private class ResponseDisposingStream : Stream
    {
        private readonly Stream _inner;
        private readonly HttpResponseMessage _response;
        private readonly HttpClient _client;
        private readonly MemoryStream? _prefix;

        public ResponseDisposingStream(Stream inner, HttpResponseMessage response, HttpClient client, byte[]? prefix = null)
        {
            _inner = inner;
            _response = response;
            _client = client;
            if (prefix != null && prefix.Length > 0)
                _prefix = new MemoryStream(prefix, writable: false);
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count)
        {
            return _prefix != null && _prefix.Position < _prefix.Length
                ? _prefix.Read(buffer, offset, count)
                : _inner.Read(buffer, offset, count);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return _prefix != null && _prefix.Position < _prefix.Length
                ? await _prefix.ReadAsync(buffer, cancellationToken)
                : await _inner.ReadAsync(buffer, cancellationToken);
        }
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                { _inner.Dispose(); }
                catch { }
                try
                { _response.Dispose(); }
                catch { }
                try
                { _client.Dispose(); }
                catch { }
            }
            base.Dispose(disposing);
        }
    }

    private async Task<Stream> GetStream(string presignedGetUrl)
    {
        HttpClient client = new();
        HttpResponseMessage response = await client.GetAsync(presignedGetUrl, HttpCompletionOption.ResponseHeadersRead);
        //Logger.LogDebug("GetStream: {Url} -> {Status}", presignedGetUrl, response.StatusCode);
        response.EnsureSuccessStatusCode();

        Stream sourceStream = await response.Content.ReadAsStreamAsync();
        //Logger.LogDebug("GetStream: content-length={Length} canread={CanRead} canseek={CanSeek}", response.Content.Headers.ContentLength, sourceStream.CanRead, sourceStream.CanSeek);

        // Probe the first bytes so we can detect an empty body early and
        // also support underlying streams that have been advanced by the probe
        // by returning those bytes as a prefix to the returned stream.
        byte[] probe = new byte[4096];
        int bytesRead = 0;
        try
        {
            if (sourceStream.CanRead)
            {
                bytesRead = await sourceStream.ReadAsync(probe.AsMemory());
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "GetStream: probe read failed");
        }

        if (bytesRead > 0)
        {
            byte[] prefix = new byte[bytesRead];
            Array.Copy(probe, 0, prefix, 0, bytesRead);
            //Logger.LogDebug("GetStream: probe read {Bytes} bytes", bytesRead);
            return new ResponseDisposingStream(sourceStream, response, client, prefix);
        }

        if (!sourceStream.CanRead || bytesRead == 0)
        {
            Logger.LogWarning("GetStream: response stream not readable or empty: content-length={Length} canread={CanRead}", response.Content.Headers.ContentLength, sourceStream.CanRead);
        }

        return new ResponseDisposingStream(sourceStream, response, client);
    }
    // Consolidated processing of v2 status envelopes returned by Aero APIs.
    private async Task<AeroResult> ProcessResult(HttpContent content, string service, string taskId)
    {
        string json = await content.ReadAsStringAsync();
        JObject obj = JObject.Parse(json);
        string? state = obj["state"]?.ToString();

        if (string.Equals(state, "FAILURE", StringComparison.OrdinalIgnoreCase))
        {
            string? err = obj["error"]?["message"]?.ToString() ?? "task failed";
            Logger.LogError("Aero task failed [{Service}/{TaskId}]: {Error}", service, taskId, err);
            return new AeroResult(false, null, err, json);
        }

        if (!string.Equals(state, "SUCCESS", StringComparison.OrdinalIgnoreCase))
        {
            // Not finished yet (PENDING/STARTED/etc.)
            return new AeroResult(false, null, null, json);
        }

        JToken? result = obj["result"] as JToken;
        string? audioUrl = result?["audio_url"]?.ToString()
            ?? result?["presigned_audio_url"]?.ToString()
            ?? result?["url"]?.ToString();

        return new AeroResult(true, audioUrl, null, json);
    }

    // Download the audio from a presigned URL and upload to S3. Returns S3 response message or null.
    private async Task<string?> FetchAndUploadAsync(string audioUrl, string outputFile, string outputFolder)
    {
        if (string.IsNullOrWhiteSpace(audioUrl))
        {
            Logger.LogError("FetchAndUploadAsync called with empty audioUrl");
            return null;
        }

        using Stream stream = await GetStream(audioUrl);
        S3Response s3resp = await S3service.UploadFileAsync(stream, true, outputFile, outputFolder);
        return s3resp.Message;
    }
    private async Task<string?> VoiceConversion(Stream source, string sourcefilename, Stream target, string targetfilename)
    {
        if (source.CanSeek)
            source.Position = 0;
        if (target.CanSeek)
            target.Position = 0;

        byte[] sourceBytes = ConvertStreamToByteArray(source);
        byte[] targetBytes = ConvertStreamToByteArray(target);
        JObject payload = [];
        JObject sourceObj = new()
        {
            ["audio_base64"] = Convert.ToBase64String(sourceBytes),
            ["audio_format"] = GetAudioFormatFromFilename(sourcefilename)
        };
        payload["source"] = sourceObj;

        JObject targetObj = new()
        {
            ["audio_base64"] = Convert.ToBase64String(targetBytes),
            ["audio_format"] = GetAudioFormatFromFilename(targetfilename)
        };
        payload["target"] = targetObj;

        payload["s3_upload"] = true;
        payload["model"] = "seed_vc"; //freevc,playdiffusion,seed_vc
        string json = payload.ToString(Formatting.None);
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        return await GetResult($"{Domain}/{VOICE_CONVERSION}", content, "task_id");
    }

    public async Task<string?> VoiceConversion(string fileName, string targetUrl)
    {
        await S3service.BucketOwner(fileName, AERO_FOLDER, Bucket);
        string tgt = $"tgt{fileName}";
        await S3service.CopyS3FileAsync(targetUrl, Bucket, AERO_FOLDER, tgt);
        await S3service.BucketOwner(tgt, AERO_FOLDER, Bucket);
        JObject payload = [];
        JObject sourceObj = new()
        {
            ["s3_path"] = $"s3://{Bucket}/{AERO_FOLDER}/{fileName}"
        };
        payload["source"] = sourceObj;

        JObject targetObj = new()
        {
            ["s3_path"] = $"s3://{Bucket}/{AERO_FOLDER}/{tgt}"
        };
        payload["target"] = targetObj;

        payload["s3_upload"] = true;
        payload["model"] = "freevc";
        string json = payload.ToString(Formatting.None);
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        return await GetResult($"{Domain}/{VOICE_CONVERSION}", content, "task_id");
    }
    public async Task<TaskStatusEnvelope> VoiceConversionStatus(string taskId)
    {
        return await GetStatus(VOICE_CONVERSION, taskId);
    }
    public async Task<AudioTaskStatusResponse> VoiceConversionStatus(string taskId, string outputFile, string outputFolder)
    {
        return await AudioTaskStatus(await VoiceConversionStatus(taskId), "Voice conversion", outputFile, outputFolder);
    }
    /// <summary>
    /// 
    /// </summary>
    /// <returns></returns>
    public async Task<string> TranscriptionLanguages()
    {
        using HttpClient httpClient = new();
        HttpResponseMessage response = await httpClient.GetAsync($"{Domain}/{LANGUAGES}");
        string jsonString =  await response.Content.ReadAsStringAsync();
        //return looks like {"languages": [{"iso":"zpz","name":"Texmelucan Zapotec"),...],"entries":[{"language_iso":"zpz","script":"Latn","method":"mms"},{"language_iso":"zpz","script":"Latn","method":"omnilingual"}]
        JObject json = JObject.Parse(jsonString);
        JArray jsonArray = json["languages"] as JArray  ?? throw new InvalidOperationException("'languages' is missing or is not a JSON array.");

        JArray isoArray = new(jsonArray.OfType<JObject>().Select(item => item["iso"]?.Value<string>()));
        return isoArray.ToString();

    }
    public async Task<string[]?> TranscriptionAsrMethods(string iso)
    {
        using HttpClient httpClient = new();
        HttpResponseMessage response = await httpClient.GetAsync($"{Domain}/{LANGUAGES}?language_iso={iso}");
        string jsonString = await response.Content.ReadAsStringAsync();
        // returns {  "languages": [{"iso": "eng", "name": "English"}], "entries": [{"language_iso": "eng", "script": "Latn", "method": "mms", "rank": 2},
        // {"language_iso": "eng", "script": "Latn", "method": "omnilingual", "rank": 1}]}
        JObject jsonObject = JObject.Parse(jsonString);
        JArray? entries = jsonObject["entries"] as JArray;

        // Order by the rank returned with each entry (lower rank = higher priority).
        List<string> ranked = entries?
            .OfType<JObject>()
            .Select(e => e["method"]?.Value<string>())
            .OfType<string>()
            .GroupBy(m => m)
            .Select(g => new
            {
                Method = g.Key,
                Rank = entries
                    .OfType<JObject>()
                    .Where(e => e["method"]?.Value<string>() == g.Key)
                    .Select(e => e["rank"]?.Value<int?>())
                    .OfType<int>()
                    .DefaultIfEmpty(int.MaxValue)
                    .Min()
            })
            .OrderBy(x => x.Rank)
            .Select(x => x.Method)
            .ToList() ?? [];

        return [.. ranked];
    }
    public async Task<string?> TranscriptionAsrSisters(string iso)
    {
        string api = $"{Domain}/{RECOMMENDATIONS}";
        var payload = new
        {
            iso
        };
        string json = JsonConvert.SerializeObject(payload);
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        return await GetResult(api, content, "task_id");
    }
    public async Task<string?> AsrSistersStatus(string taskId)
    {
        TaskStatusEnvelope? env = await GetStatus(RECOMMENDATIONS, taskId);
        if (env == null || !string.Equals(env.State, "SUCCESS", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            if (env.Result != null)
            {
                string ret = JsonConvert.SerializeObject(env.Result["result"] ?? env.Result);
                return ret;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to parse transcription status response: {Json}", env.Result);
            throw;
        }
        return null;
    }
    private static string? CleanupResult(string tmp)
    {
        return tmp?.Replace("\"", "").Replace(" ", "").ReplaceLineEndings().Replace(Environment.NewLine, "").Trim('[', ']', '"', ' ');

    }
    private async Task<string[]?> Transcription(
        Stream stream, string filename, string lang_iso, bool romanize, float[]? timing = null)
    {
        // Build JSON payload using the unified "clips" array for inline audio (Aero v2)
        string api = $"{Domain}{TRANSCRIPTION}";

        if (stream.CanSeek)
            stream.Position = 0;
        byte[] bytes = ConvertStreamToByteArray(stream);
        JObject payload = [];

        JArray audioClips = [];
        JObject clip = new()
        {
            ["audio_base64"] = Convert.ToBase64String(bytes),
            ["audio_format"] = GetAudioFormatFromFilename(filename)
        };
        audioClips.Add(clip);
        // Aero v2: audio sources (s3_path or inline audio_base64+audio_format) go in the unified "clips" array.
        payload["clips"] = audioClips;

        payload["language_iso"] = lang_iso;
        // choose default method
        //aero will choose default method
        //string? method = (await TranscriptionAsrMethods(lang_iso))?.FirstOrDefault();
        //if (!string.IsNullOrEmpty(method))
        //    payload["method"] = method;

        payload["s3_upload"] = true;
        payload["romanize"] = romanize;

        if (timing != null && timing.Length > 0)
        {
            // Aero v2: timestamps live on the individual clip, not at the request root.
            JArray timestamps = [.. timing];
            clip["timestamps"] = timestamps;
        }

        payload["timestamp_level"] = "chunk";
        payload["best_quality"] = false;

        string json = payload.ToString(Formatting.None);
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");

        string? tmp = await GetResult(api, content, "task_id");
        if (tmp == null)
            return null;
        string? result = CleanupResult(tmp);
        return result?.Split(',');
    }
    public async Task<string[]?> Transcription(string[] fileUrls, string lang_iso, bool romanize)
    {
        string api = $"{Domain}{TRANSCRIPTION}";
        // Copy files to S3 input folder and build clips
        List<string> s3paths = [];
        int count = 1;
        foreach (string fileUrl in fileUrls)
        {
            Uri uri = new(fileUrl);
            string ext = Path.GetExtension(uri.LocalPath);
            string tgt = $"{count}{DateTime.Now.Ticks}{ext}";
            await S3service.CopyS3FileAsync(fileUrl, Bucket, AERO_FOLDER, tgt);
            await S3service.BucketOwner(tgt, AERO_FOLDER, Bucket);
            s3paths.Add($"s3://{Bucket}/{AERO_FOLDER}/{tgt}");
            count++;
        }

        JObject payload = [];
        if (s3paths.Count > 0)
            payload["clips"] = BuildClipArray(s3paths);

        payload["language_iso"] = lang_iso;
        //don't send in method - they will default to the best one
        //string? method = (await TranscriptionAsrMethods(lang_iso))?.FirstOrDefault();
        //if (!string.IsNullOrEmpty(method))
        //    payload["method"] = method;

        payload["s3_upload"] = true;
        payload["romanize"] = romanize;
        payload["timestamp_level"] = "chunk";
        payload["best_quality"] = false;

        string json = payload.ToString(Formatting.None);
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        string? tmp = await GetResult(api, content, "task_id");
        if (tmp == null)
            return null;
        string? result = CleanupResult(tmp);
        return result?.Split(',');
    }
    /// <summary>
    /// 
    /// </summary>
    /// <param name="fileUrls">The files containing the audio to transcribe.</param>
    /// <param name="lang_iso">The ISO code of the language to transcribe the audio into</param>
    /// <param name="romanize">Whether to romanize the transcription</param>
    /// <param name="method">The transcription method to use</param>
    /// <param name="phonetic">Whether to use phonetic transcription</param>
    /// <param name="timing">verse timing</param>
    /// <returns></returns>
    public async Task<string[]?> TranscriptionNew(string[] fileUrls, string lang_iso, bool romanize, bool phonetic, string? method = null, float[]? timing = null)
    {
        // Copy files to S3 and build payload
        List<string> s3paths = [];
        int count = 1;
        string fn = DateTime.Now.Ticks.ToString();
        foreach (string fileUrl in fileUrls)
        {
            Uri uri = new(fileUrl);
            string ext = Path.GetExtension(uri.LocalPath);
            string tgt = $"{count}{fn}{ext}";
            await S3service.CopyS3FileAsync(fileUrl, Bucket, AERO_FOLDER, tgt);
            await S3service.BucketOwner(tgt, AERO_FOLDER, Bucket);
            s3paths.Add($"s3://{Bucket}/{AERO_FOLDER}/{tgt}");
            count++;
        }

        // Aero v2: phonetic is no longer a separate endpoint - it is requested as method="phonetic"
        // on the transcriptions endpoint.
        string api = $"{Domain}/{TRANSCRIPTION}";

        JObject payload = [];
        if (s3paths.Count > 0)
            payload["clips"] = BuildClipArray(s3paths, timing);

        payload["language_iso"] = lang_iso;
        if (phonetic)
        {
            payload["method"] = "phonetic";
        }
        else if (!string.IsNullOrEmpty(method))
        {
            payload["method"] = method;
        }
        /* let aero pick
        else
        {
            string? defaultMethod = (await TranscriptionAsrMethods(lang_iso))?.FirstOrDefault();
            if (!string.IsNullOrEmpty(defaultMethod))
                payload["method"] = defaultMethod;
        }
        */

        payload["s3_upload"] = true;
        payload["romanize"] = romanize;
        payload["timestamp_level"] = "chunk";
        payload["best_quality"] = false;

        string json = payload.ToString(Formatting.None);
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        string? tmp = await GetResult(api, content, "task_id");
        if (tmp == null)
            return null;
        string? result = CleanupResult(tmp);
        return result?.Split(',');
    }

    public async Task<TranscriptionStatusResponse?> TranscriptionStatus(string taskId, bool phonetic)
    {
        // Aero v2: both regular and phonetic tasks are polled from the unified transcriptions endpoint.
        TaskStatusEnvelope? env = await GetStatus(TRANSCRIPTION, taskId);
        return env == null ? null : ParseTranscriptionStatus(env, phonetic);
    }

    public async Task<TranscriptionResponse?> TranscriptionResult(string taskId, bool phonetic)
    {
        TranscriptionStatusResponse? status = await TranscriptionStatus(taskId, phonetic);
        if (status == null || !string.Equals(status.State, "SUCCESS", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            string? transcription = ExtractTranscriptionText(status.Result.Items);
            if (string.IsNullOrWhiteSpace(transcription))
                return null;

            int transcriptionId = status.Result.Items
                .SelectMany(item => item.Segments)
                .Select(segment => segment.LogId ?? 0)
                .FirstOrDefault(id => id != 0);

            return new TranscriptionResponse
            {
                Transcription = transcription,
                TranscriptionId = transcriptionId
            };
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to parse transcription status response: {Json}", status);
            throw;
        }
    }

    private static TranscriptionStatusResponse ParseTranscriptionStatus(TaskStatusEnvelope env, bool phonetic)
    {
        TranscriptionStatusResult result = ParseTranscriptionStatusResult(env.Result, phonetic);
        TranscriptionProgress progress = new(CountCompletedItems(result.Items), result.Total);
        return new TranscriptionStatusResponse(env.Task_id, env.State, result, progress, env.Error);
    }

    private static TranscriptionStatusResult ParseTranscriptionStatusResult(JToken? result, bool phonetic)
    {
        List<TranscriptionStatusItem> items = [.. GetTranscriptionStatusItems(result).Select(item => ParseTranscriptionStatusItem(item, phonetic))];

        // A top-level result array has no named "total"; Newtonsoft throws on string keys
        // against a JArray, so only read "total" when result is an object.
        int total = (result as JObject)?["total"]?.Value<int>() ?? items.Count;
        return new TranscriptionStatusResult(total, items);
    }

    private static IEnumerable<JToken> GetTranscriptionStatusItems(JToken? result)
    {
        if (result == null)
            yield break;

        if (result is JObject resultObject)
        {
            if (resultObject["items"] is JArray items)
            {
                foreach (JToken item in items)
                    yield return item;
                yield break;
            }

            yield return resultObject;
            yield break;
        }

        if (result is JArray resultArray)
        {
            foreach (JToken item in resultArray)
            {
                foreach (JToken nested in GetTranscriptionStatusItems(item))
                    yield return nested;
            }
        }
    }

    private static TranscriptionStatusItem ParseTranscriptionStatusItem(JToken item, bool phonetic)
    {
        string clip = item["clip"]?.ToString() ?? item["name"]?.ToString() ?? string.Empty;
        string state = item["state"]?.ToString() ?? "PENDING";
        List<TranscriptionStatusSegment> segments = [.. GetTranscriptionStatusSegments(item["segments"]).Select(segment => ParseTranscriptionStatusSegment(segment, phonetic))];

        TranscriptionProgress progress = new(
            string.Equals(state, "SUCCESS", StringComparison.OrdinalIgnoreCase) || string.Equals(state, "FAILURE", StringComparison.OrdinalIgnoreCase) ? segments.Count : 0,
            segments.Count > 0 ? segments.Count : 1);

        return new TranscriptionStatusItem(clip, state, segments, progress, item["error"]);
    }

    private static IEnumerable<JToken> GetTranscriptionStatusSegments(JToken? segments)
    {
        if (segments == null)
            yield break;

        if (segments is JArray segmentArray)
        {
            foreach (JToken segment in segmentArray)
                yield return segment;
            yield break;
        }

        yield return segments;
    }

    private static TranscriptionStatusSegment ParseTranscriptionStatusSegment(JToken segment, bool phonetic)
    {
        string text = string.Empty;
        string? method = null;
        string? langCode = null;
        int? logId = null;

        // Aero v2: each segment carries a "transcriptions" array; each entry identifies its source
        // model via "method" (e.g. "omnilingual", "phonetic") and carries its own lang_code/log_id.
        // An empty array means there is no result for this segment.
        if (segment["transcriptions"] is JArray transcriptions && transcriptions.Count > 0)
        {
            JToken? chosen = null;
            if (phonetic)
                chosen = transcriptions.FirstOrDefault(t =>
                    string.Equals(t["method"]?.ToString(), "phonetic", StringComparison.OrdinalIgnoreCase));
            // When not requesting phonetic (or no phonetic entry exists), prefer a non-phonetic entry.
            chosen ??= transcriptions.FirstOrDefault(t =>
                    !string.Equals(t["method"]?.ToString(), "phonetic", StringComparison.OrdinalIgnoreCase))
                ?? transcriptions[0];

            text = chosen?["transcription"]?.ToString() ?? string.Empty;
            method = chosen?["method"]?.ToString();
            langCode = chosen?["lang_code"]?.ToString();
            logId = chosen?["log_id"]?.Value<int>() ?? segment["log_id"]?.Value<int>();
        }

        return new TranscriptionStatusSegment(
            segment["start"]?.Value<float>() ?? 0,
            segment["end"]?.Value<float>() ?? segment["start"]?.Value<float>() ?? 0,
            text,
            logId,
            method,
            langCode);
    }

    private static int CountCompletedItems(IEnumerable<TranscriptionStatusItem> items)
    {
        return items.Count(item =>
            string.Equals(item.State, "SUCCESS", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.State, "FAILURE", StringComparison.OrdinalIgnoreCase));
    }

    private static string? ExtractTranscriptionText(IEnumerable<TranscriptionStatusItem> items)
    {
        List<(float Start, float End, string Text)> segments = [];

        foreach (TranscriptionStatusItem item in items)
        {
            foreach (TranscriptionStatusSegment segment in item.Segments)
            {
                if (string.IsNullOrWhiteSpace(segment.Transcription))
                    continue;

                segments.Add((segment.Start, segment.End, segment.Transcription.Trim()));
            }
        }

        return segments.Count == 0 ? null : string.Join(" ", segments.OrderBy(s => s.Start).ThenBy(s => s.End).Select(s => s.Text));
    }

    //if small enough to fit in the request
    public async Task<string?> AudioInfilling(string base64data, string filename, string? replacements = null)
    {
        // Build JSON payload per new AudioInfilling API
        JObject payload = new()
        {
            ["audio_base64"] = base64data,
            ["audio_format"] = GetAudioFormatFromFilename(filename)
        };

        if (!string.IsNullOrEmpty(replacements))
        {
            try
            {
                JToken rep = JToken.Parse(replacements);
                payload["replacements"] = rep;
            }
            catch (JsonException)
            {
                // If replacements is not valid JSON, send as raw string field
                payload["replacements"] = replacements;
            }
        }

        payload["s3_upload"] = true;

        string json = payload.ToString(Formatting.None);
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        return await GetResult($"{Domain}/{AUDIO_INFILLING}", content, "task_id");
    }

    /*public async Task<string?> AudioInfilling(string base64data, string filename, string? modifiedText = null,
    string? inputText = null, string? wordTimes = null, string[]? replacementAudioUrls = null, string? replacements = null)
    {
        byte[] fileBytes = Convert.FromBase64String(base64data);
        MemoryStream fileStream = new (fileBytes);
        MultipartFormDataContent multipartContent = AddFileToRequest(fileStream, filename, "file");

        // Add modified_text parameter if provided
        if (!string.IsNullOrEmpty(modifiedText))
            multipartContent.Add(new StringContent(modifiedText), "modified_text");

        // Add optional parameters
        if (!string.IsNullOrEmpty(inputText))
            multipartContent.Add(new StringContent(inputText), "input_text");

        if (!string.IsNullOrEmpty(wordTimes))
            multipartContent.Add(new StringContent(wordTimes), "word_times");

        if (!string.IsNullOrEmpty(replacements))
            multipartContent.Add(new StringContent(replacements), "replacements");

        // Handle replacement audio files
        if (replacementAudioUrls != null && replacementAudioUrls.Length > 0)
        {
            foreach (string audioUrl in replacementAudioUrls)
            {
                Stream audioStream = await GetStream(audioUrl);
                string audioFilename = GetFileName(audioUrl);
                AddFileToRequest(audioStream, audioFilename, "replacement_audio_files", multipartContent);
            }
        }

        AddSaveS3(multipartContent, true);
        return await GetResult($"{Domain}/{AUDIO_INFILLING}", multipartContent, "task_id");
    }
    */
    //not small enough to fit in the request - send an s3 file that has been put in aero input_files
    public async Task<string?> AudioInfilling(string fileName, string? modifiedText = null,
        string? inputText = null, string? wordTimes = null, string[]? replacementAudioUrls = null, string? replacements = null)
    {
        await S3service.BucketOwner(fileName, AERO_FOLDER, Bucket);

        JObject payload = new()
        {
            ["s3_path"] = $"s3://{Bucket}/{AERO_FOLDER}/{fileName}"
        };

        if (!string.IsNullOrEmpty(modifiedText))
            payload["modified_text"] = modifiedText;

        if (!string.IsNullOrEmpty(inputText))
            payload["input_text"] = inputText;

        if (!string.IsNullOrEmpty(wordTimes))
        {
            try
            {
                JToken wt = JToken.Parse(wordTimes);
                payload["word_times"] = wt;
            }
            catch (JsonException)
            {
                payload["word_times"] = wordTimes;
            }
        }

        // Process replacements: either provided JSON or build from replacementAudioUrls
        if (!string.IsNullOrEmpty(replacements))
        {
            try
            {
                JToken rep = JToken.Parse(replacements);
                payload["replacements"] = rep;
            }
            catch (JsonException)
            {
                payload["replacements"] = replacements;
            }
        }

        if ((replacementAudioUrls != null && replacementAudioUrls.Length > 0))
        {
            JArray reps = payload["replacements"] as JArray ?? [];
            int count = 1;
            foreach (string audioUrl in replacementAudioUrls)
            {
                string audioFilename = GetFileName(audioUrl);
                string replName = $"repl{count}_{audioFilename}";
                await S3service.CopyS3FileAsync(audioUrl, Bucket, AERO_FOLDER, replName);
                await S3service.BucketOwner(replName, AERO_FOLDER, Bucket);

                JObject repObj = new()
                {
                    ["start"] = 0,
                    ["end"] = 0,
                    ["audio_filename"] = replName,
                    ["audio_s3_path"] = $"s3://{Bucket}/{AERO_FOLDER}/{replName}"
                };
                reps.Add(repObj);
                count++;
            }
            payload["replacements"] = reps;
        }

        payload["s3_upload"] = true;
        string json = payload.ToString(Formatting.None);
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        return await GetResult($"{Domain}/{AUDIO_INFILLING}", content, "task_id");
    }

    public async Task<TaskStatusEnvelope> AudioInfillingStatus(string taskId)
    {
        return await GetStatus(AUDIO_INFILLING, taskId);
    }

    public async Task<AudioTaskStatusResponse> AudioInfillingStatus(string taskId, string outputFile, string outputFolder)
    {
        return await AudioTaskStatus(await AudioInfillingStatus(taskId), "Audio infilling", outputFile, outputFolder);
    }
}
/// <summary>
/// An Aero call failed. Code is Aero's error code (NOT_FOUND, VALIDATION_ERROR, INTERNAL_ERROR,
/// SERVICE_UNAVAILABLE...) or one of ours (TASK_FAILED, NO_AUDIO, AUTH_FAILED), so clients can
/// show a localized message instead of the English text.
/// </summary>
public class AeroApiException(string code, string message, System.Net.HttpStatusCode? statusCode = null)
    : HttpRequestException(message, null, statusCode)
{
    public const string TaskFailed = "TASK_FAILED";
    public const string NoAudio = "NO_AUDIO";
    public const string AuthFailed = "AUTH_FAILED";

    public string Code { get; } = code;

    /// <summary>Read Aero's { "code", "message" } error body; falls back to HTTP_{status}.</summary>
    public static AeroApiException FromResponse(System.Net.HttpStatusCode statusCode, string body, string context)
    {
        string? code = null;
        string? message = null;
        try
        {
            if (JToken.Parse(body) is JObject json)
            {
                code = json["code"]?.Type == JTokenType.String ? json["code"]!.ToString() : null;
                message = json["message"]?.Type == JTokenType.String ? json["message"]!.ToString() : null;
            }
        }
        catch (JsonException)
        {
            // not JSON: keep the raw body as the message
        }
        return new AeroApiException(
            string.IsNullOrWhiteSpace(code) ? $"HTTP_{(int)statusCode}" : code,
            $"{context}: {(string.IsNullOrWhiteSpace(message) ? body : message)}",
            statusCode);
    }
}
public class FileUrlRequest
{
    public string FileUrl { get; set; } = "";
}
public class FileUploadModel
{
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string Data { get; set; } = "";
}
public class SourceTargetRequest
{
    public string SourceUrl { get; set; } = "";
    public string TargetUrl { get; set; } = "";
}
public class TranscriptionRequest
{
    /// <summary>
    /// link to file
    /// </summary>
    public string FileUrl { get; set; } = "";
    public string Iso { get; set; } = "";
    public bool Romanize { get; set; } = true;
}
public class TranscriptionResponse
{
    public string Transcription { get; set; } = ""; // The transcription of the audio in the target language.
    public int TranscriptionId { get; set; } // The ID of the transcription log entry.
}
public sealed record TranscriptionStatusResponse(
    string TaskId,
    string State,
    TranscriptionStatusResult Result,
    TranscriptionProgress Progress,
    JToken? Error);

public sealed record TranscriptionStatusResult(
    int Total,
    List<TranscriptionStatusItem> Items);

public sealed record TranscriptionStatusItem(
    string Clip,
    string State,
    List<TranscriptionStatusSegment> Segments,
    TranscriptionProgress Progress,
    JToken? Error);

public sealed record TranscriptionProgress(
    int Completed,
    int Total);

/// <summary>
/// Poll result for an audio task (noise removal, voice conversion, infilling).
/// State is Aero's task state (PENDING, STARTED, SUCCESS...). Message is the signed S3 link to the
/// result audio and is set only once the task succeeded (the name matches the S3 response the
/// endpoints returned before, so older clients that look only for message keep working).
/// </summary>
public sealed record AudioTaskStatusResponse(
    string TaskId,
    string State,
    TranscriptionProgress? Progress,
    string? Error,
    string? Message)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Uploaded { get; init; }
}

public sealed record TranscriptionStatusSegment(
    float Start,
    float End,
    string Transcription,
    int? LogId,
    string? Method,
    string? LangCode);

public class AudioInfillingRequest
{
    /// <summary>
    /// link to file
    /// </summary>
    public string FileUrl { get; set; } = "";
    /// <summary>
    /// The modified/target text for the audio (optional if ReplacementAudioFiles or Replacements are provided)
    /// </summary>
    public string? ModifiedText { get; set; }
    /// <summary>
    /// The original text of the audio (required if ModifiedText is provided)
    /// </summary>
    public string? InputText { get; set; }
    /// <summary>
    /// JSON list of word timestamps (optional)
    /// </summary>
    public string? WordTimes { get; set; }
    /// <summary>
    /// List of replacement audio file URLs (optional if InputText and ModifiedText are given)
    /// </summary>
    public string[]? ReplacementAudioFiles { get; set; }
    /// <summary>
    /// JSON list of AudioInfillingReplacement objects (optional)
    /// </summary>
    public string? Replacements { get; set; } //{"start": 1.0, "end": 2.0, "audio_base64": "..."}]
}
public class WordTime
{
    public string Word { get; set; } = "";
    public float Start { get; set; }
    public float End { get; set; }
}
public class AudioInfillingReplacement
{
    public float Start { get; set; }
    public float End { get; set; }
    public string AudioBase64 { get; set; } = "";
}
public class AudioInfillingFileUploadModel
{
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string Data { get; set; } = "";
    /// <summary>
    /// The modified/target text for the audio (optional if ReplacementAudioFiles or Replacements are provided)
    /// </summary>
    public string? ModifiedText { get; set; }
    /// <summary>
    /// The original text of the audio (required if ModifiedText is provided)
    /// </summary>
    public string? InputText { get; set; }
    /// <summary>
    /// JSON list of word timestamps (optional)
    /// </summary>
    public string? WordTimes { get; set; }
    /// <summary>
    /// List of replacement audio file URLs (optional)
    /// </summary>
    public string[]? ReplacementAudioFiles { get; set; }
    /// <summary>
    /// JSON list of AudioInfillingReplacement objects (optional)
    /// </summary>
    public string? Replacements { get; set; }
}
public class AudioInfillingFileUploadModelPhase1
{
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string Data { get; set; } = ""; //base64 audio data of original file
    public string Replacements { get; set; } = ""; //format {"start": 8.04,"end": 9.00, "audio_format": "audio/mpeg", "audio_base64": "//..."}

}

public record AeroResult(bool Success, string? AudioUrl, string? ErrorMessage, string RawJson);















