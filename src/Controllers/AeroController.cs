using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SIL.Transcriber.Services;
using SIL.Transcriber.Services.Contracts;

namespace SIL.Transcriber.Controllers;

/// <summary>Error body for a failed Aero call: Aero's code (or ours) and the English message.</summary>
public sealed record AeroErrorResponse(string Code, string Message);

/// <summary>
/// API to interact with Aero services
/// </summary>
/// <param name="service"></param>
/// <param name="loggerFactory"></param>
/// <param name="s3"></param>
[Route("api/[controller]")]
public class AeroController(AeroService service, ILoggerFactory loggerFactory, IS3Service s3) : Controller
{
    private readonly AeroService _service = service;
    private readonly IS3Service _s3 = s3;
    private ILogger Logger { get; set; } = loggerFactory.CreateLogger("AeroController");
    private ObjectResult HandleError(Exception ex, string context)
    {
        Logger.LogError(ex, "Error in {Context}: {Message}", context, ex.Message);
        // Aero errors carry a code the client localizes; message stays for logs and details.
        if (ex is AeroApiException aero)
            return StatusCode((int)(aero.StatusCode ?? System.Net.HttpStatusCode.InternalServerError),
                new AeroErrorResponse(aero.Code, aero.Message));
        return ex is HttpRequestException httpEx && httpEx.StatusCode.HasValue
            ? StatusCode((int)httpEx.StatusCode.Value, ex.Message)
            : StatusCode(500, ex.Message);
    }
    /// <summary>
    /// Poll an audio task and, once it succeeded, add a signed link to the result saved in S3.
    /// </summary>
    private async Task<IActionResult> CheckAudioTask(string taskId,
        Func<string, string, string, Task<AudioTaskStatusResponse>> check, string context)
    {
        string outputFile = taskId + ".wav";
        try
        {
            AudioTaskStatusResponse status = await check(taskId, outputFile, "AI");
            if (!status.Uploaded)
                return Ok(status);
            Models.S3Response url = _s3.SignedUrlForGet(outputFile, "AI", "audio/wav");
            return Ok(status with { Message = url.Message });
        }
        catch (Exception ex)
        {
            return HandleError(ex, context);
        }
    }
    #region NoiseRemoval
    /// <summary>
    /// send uploaded audio to send on to aero noise removal
    /// </summary>
    /// <param name="model">load audio into body FileUploadModel</param>
    /// <returns>taskId</returns>
    [AllowAnonymous]
    [HttpPost("noiseremoval")]
    public async Task<IActionResult> PostNR([FromBody] FileUploadModel model)
    {
        if (model == null || string.IsNullOrEmpty(model.Data))
        {
            return BadRequest("Invalid file data.");
        }

        try
        {
            string? taskId = await _service.NoiseRemoval(model.Data, model.FileName);
            return Ok(taskId);
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(PostNR));
        }
    }
    /// <summary>
    /// send an s3 get url in the body to send on to aero noise removal
    /// </summary>
    /// <param name="request">save audio to s3 and send link in FileUrlRequest body</param>
    /// <returns>taskId</returns>
    [AllowAnonymous]
    [HttpPost("noiseremoval/fromfile")]
    public async Task<IActionResult> PostS3NR([FromBody] FileUrlRequest request)
    {
        if (string.IsNullOrEmpty(request.FileUrl))
        {
            return BadRequest("File URL is missing.");
        }
        //Logger.LogInformation("Received S3 signed URL: {FileUrl}", request.FileUrl);
        try
        {
            string? taskId = await _service.NoiseRemoval(request.FileUrl);
            return Ok(taskId);
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(PostS3NR));
        }
    }

    /// <summary>
    /// check to see if noise removal task is complete - save result to s3 file
    /// </summary>
    /// <param name="taskId">taskId from noiseremoval call</param>
    /// <returns>the task's state and progress; message is a link to the S3 file once it succeeded</returns>
    [AllowAnonymous]
    [HttpGet("noiseremoval/s3/{taskId}")]
    public async Task<IActionResult> CheckNRFile([FromRoute] string taskId)
    {
        return await CheckAudioTask(taskId, _service.NoiseRemovalStatus, nameof(CheckNRFile));
    }
    #endregion
    #region VoiceConversion
    /// <summary>
    /// send an s3 get url in the body to send on to aero voice conversion
    /// </summary>
    /// <param name="request">save audio to s3 and send link in FileUrlRequest body</param>
    /// <returns>taskId</returns>
    [AllowAnonymous]
    [HttpPost("voiceconversion/fromfile")]
    public async Task<IActionResult> PostS3VC([FromBody] SourceTargetRequest request)
    {
        if (string.IsNullOrEmpty(request.SourceUrl) || string.IsNullOrEmpty(request.TargetUrl))
        {
            return BadRequest("File URL is missing.");
        }
        //Logger.LogInformation("Received S3 signed URL: {S} {T}", request.SourceUrl, request.TargetUrl);
        try
        {
            string? taskId = await _service.VoiceConversion(request.SourceUrl, request.TargetUrl);
            return Ok(taskId);
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(PostS3VC));
        }
    }

    /// <summary>
    /// check to see if voice conversion task is complete - save result to s3 file
    /// </summary>
    /// <param name="taskId">taskId from voice conversion call</param>
    /// <returns>the task's state and progress; message is a link to the S3 file once it succeeded</returns>
    [AllowAnonymous]
    [HttpGet("voiceconversion/s3/{taskId}")]
    public async Task<IActionResult> CheckVCFile([FromRoute] string taskId)
    {
        return await CheckAudioTask(taskId, _service.VoiceConversionStatus, nameof(CheckVCFile));
    }
    #endregion
    #region Transcription
    [AllowAnonymous]
    [HttpGet("transcription/languages")]
    public async Task<IActionResult> TranscriptionLanguages()
    {
        try
        {
            return Ok(await _service.TranscriptionLanguages());
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(TranscriptionLanguages));
        }
    }
    [AllowAnonymous]
    [HttpGet("transcription/asrlanguages/{iso}")]
    public async Task<IActionResult> TranscriptionAsrMethods([FromRoute] string iso)
    {
        try
        {
            return Ok(await _service.TranscriptionAsrMethods(iso));
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(TranscriptionAsrMethods));
        }
    }
    [AllowAnonymous]
    [HttpGet("transcription/asrsisters")]
    public async Task<IActionResult> TranscriptionAsrSisters([FromQuery] string iso)
    {
        if (string.IsNullOrWhiteSpace(iso))
            return BadRequest("iso is required");
        try
        {
            return Ok(await _service.TranscriptionAsrSisters(iso));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(TranscriptionAsrSisters));
        }
    }
    /// <summary>
    /// check to see if transcription task is complete
    /// </summary>
    /// <param name="taskId">taskId from voice conversion call</param>
    /// <returns>null if not done or a File</returns>
    [AllowAnonymous]
    [HttpGet("transcription/asrsisters/{taskId}")]
    public async Task<IActionResult> CheckSisters([FromRoute] string taskId)
    {
        try
        {
            return Ok(await _service.AsrSistersStatus(taskId));
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(CheckSisters));
        }
    }
    /// <summary>
    /// send an s3 get url in the body to send on to aero transcription
    /// </summary>
    /// <param name="request">save audio to s3 and send link in FileUrlRequest body</param>
    /// <returns>taskId</returns>
    [AllowAnonymous]
    [HttpPost("transcription/fromfile")]
    public async Task<IActionResult> PostS3Transcription([FromBody] TranscriptionRequest request)
    {
        if (string.IsNullOrEmpty(request.FileUrl) || string.IsNullOrEmpty(request.Iso))
        {
            return BadRequest("File URL or Iso is missing.");
        }
        //Logger.LogInformation("Received URL: {S} {L}", request.FileUrl, request.Iso);
        try
        {
            string[]? tasks = await _service.Transcription([request.FileUrl], request.Iso, request.Romanize);
            return Ok(tasks?.FirstOrDefault());
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(PostS3Transcription));
        }
    }
    /// <summary>
    /// check to see if transcription task is complete
    /// </summary>
    /// <param name="taskId">taskId from the transcription call</param>
    /// <param name="phonetic">when true, select the phonetic (method="phonetic") result from the
    /// unified transcription status. As of Aero v2 there is no separate phonetic endpoint - both
    /// regular and phonetic results are polled from /v2/transcriptions and distinguished by method.</param>
    /// <returns>null if not done or a File</returns>
    [AllowAnonymous]
    [HttpGet("transcription/{taskId}")]
    public async Task<IActionResult> CheckTranscription([FromRoute] string taskId, [FromQuery] bool phonetic = false)
    {
        try
        {
            return Ok(await _service.TranscriptionStatus(taskId, phonetic));
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(CheckTranscription));
        }
    }
    /// <summary>
    /// check to see if a phonetic transcription task is complete.
    /// As of Aero v2 the dedicated /v2/phonetic-transcriptions endpoint has been removed; the task
    /// is polled from the unified /v2/transcriptions endpoint and the phonetic (method="phonetic")
    /// result is selected from the segment's transcriptions array.
    /// </summary>
    /// <param name="taskId">taskId from the transcription call</param>
    /// <returns>null if not done or a File</returns>
    [AllowAnonymous]
    [HttpGet("phonetic/{taskId}")]
    public async Task<IActionResult> CheckPhoneticTranscription([FromRoute] string taskId)
    {
        try
        {
            return Ok(await _service.TranscriptionStatus(taskId, true));
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(CheckPhoneticTranscription));
        }
    }
    #endregion
    #region Infilling
    /// <summary>
    /// send uploaded audio to send on to aero audio infilling
    /// </summary>
    /// <param name="model">load audio and parameters into body AudioInfillingRequestPhase1
    /// replacements format [ {"start": 8.04,"end": 9.00, "audio_format": "audio/mpeg", "audio_base64": "//..."}]</param>
    /// <returns>taskId</returns>
    [AllowAnonymous]
    [HttpPost("infilling")]
    public async Task<IActionResult> PostInfilling([FromBody] AudioInfillingFileUploadModelPhase1 model)
    {
        if (model == null || string.IsNullOrEmpty(model.Data))
        {
            return BadRequest("Invalid file data.");
        }

        // Require either ModifiedText or ReplacementAudioFiles/Replacements
        if (string.IsNullOrEmpty(model.Replacements))
        {
            return BadRequest("Replacements must be provided.");
        }
        /*
        // If ModifiedText is provided, InputText is required
        if (!string.IsNullOrEmpty(model.ModifiedText) && string.IsNullOrEmpty(model.InputText))
        {
            return BadRequest("InputText is required when ModifiedText is provided.");
        }
        */
        try
        {
            string? taskId = await _service.AudioInfilling(model.Data, model.FileName,  model.Replacements);
            return Ok(taskId);
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(PostInfilling));
        }
    }
    /// <summary>
    /// send an s3 get url in the body to send on to aero audio infilling
    /// </summary>
    /// <param name="request">save audio to s3 and send link in AudioInfillingRequest body</param>
    /// <returns>taskId</returns>
    [AllowAnonymous]
    [HttpPost("infilling/fromfile")]
    public async Task<IActionResult> PostS3Infilling([FromBody] AudioInfillingRequest request)
    {
        if (string.IsNullOrEmpty(request.FileUrl))
        {
            return BadRequest("File URL is missing.");
        }

        // Require either ModifiedText or ReplacementAudioFiles/Replacements
        if (string.IsNullOrEmpty(request.ModifiedText) &&
            (request.ReplacementAudioFiles == null || request.ReplacementAudioFiles.Length == 0) &&
            string.IsNullOrEmpty(request.Replacements))
        {
            return BadRequest("Either ModifiedText or ReplacementAudioFiles/Replacements must be provided.");
        }

        // If ModifiedText is provided, InputText is required
        if (!string.IsNullOrEmpty(request.ModifiedText) && string.IsNullOrEmpty(request.InputText))
        {
            return BadRequest("InputText is required when ModifiedText is provided.");
        }

        //Logger.LogInformation("Received S3 signed URL: {FileUrl}", request.FileUrl);
        try
        {
            string? taskId = await _service.AudioInfilling(request.FileUrl, request.ModifiedText,
                request.InputText, request.WordTimes, request.ReplacementAudioFiles, request.Replacements);
            return Ok(taskId);
        }
        catch (Exception ex)
        {
            return HandleError(ex, nameof(PostS3Infilling));
        }
    }

    /// <summary>
    /// check to see if audio infilling task is complete - save result to s3 file
    /// </summary>
    /// <param name="taskId">taskId from infilling call</param>
    /// <returns>the task's state and progress; message is a link to the S3 file once it succeeded</returns>
    [AllowAnonymous]
    [HttpGet("infilling/s3/{taskId}")]
    public async Task<IActionResult> CheckInfillingFile([FromRoute] string taskId)
    {
        return await CheckAudioTask(taskId, _service.AudioInfillingStatus, nameof(CheckInfillingFile));
    }
    #endregion
}

