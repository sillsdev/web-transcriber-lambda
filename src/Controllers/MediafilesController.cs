using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SIL.Transcriber.Models;
using SIL.Transcriber.Services;
using System.Net;
using System.Net.Mime;

namespace SIL.Transcriber.Controllers
{

    public class MediafilesController(
        ILoggerFactory loggerFactory,
        IJsonApiOptions options,
        IResourceGraph resourceGraph,
        IResourceService<Mediafile, int> resourceService,
        ICurrentUserContext currentUserContext,
        UserService userService
        ) : BaseController<Mediafile>(
            loggerFactory,
            options,
            resourceGraph,
            resourceService,
            currentUserContext,
            userService
            )
    {
        private readonly MediafileService _service = (MediafileService)resourceService;

        //POST will return your new mediafile with a PUT signed url in Audiourl.
        //POST/file expects mediafile and file to be in MultiPartForm. It will upload the file and return new mediafile with nothing in audiourl.
        //GET/{id} will return mediafile record without refreshing Audiourl.
        //GET/{id}/file will return the file directly
        //GET/{id}/fileurl will return mediafile with new GET signed url in Audiourl.
        //AllowAnonymous
        //GET/"fromfile/{s3File}" will return mediafile associated with s3 filename
        //PATCH/{id}/fileinfo/{filesize}/{duration}") will update filesize and duration in mediafile
        //called from s3 trigger - no auth
        [AllowAnonymous]
        [HttpGet("fromfile/{plan}/{s3File}")]
        public IActionResult GetFromFile(
            [FromRoute] int plan,
            [FromRoute] string s3File
        )
        {
            Mediafile? response = _service.GetFromFile(plan, s3File);
            return response == null ? NotFound() : Ok(response);
        }
        [AllowAnonymous]
        [HttpGet("fromfile/{plan}/{s3File}/{segments}")]
        public IActionResult GetFromFileSegments(
            [FromRoute] int plan,
            [FromRoute] string s3File,
            [FromRoute] string segments
)
        {
            Mediafile? response = _service.GetFromFile(plan, s3File, segments);
            return response == null ? NotFound() : Ok(response);
        }
        [AllowAnonymous]
        [HttpGet("{id}/folder")]
        public async Task<IActionResult> GetFolderAsync([FromRoute] int id)
        {

            S3Response response = await _service.GetFolder(id);
            return Ok(response);
        }
        [Authorize]
        [HttpGet("{id}/fileurl")]
        public IActionResult GetFile([FromRoute] int id)
        {

            Mediafile? response = _service.GetFileSignedUrl(id);
            return Ok(response);
        }

        [AllowAnonymous]
        [HttpGet("{id}/file")]
        public async Task<IActionResult> GetFileDirect([FromRoute] int id)
        {
            S3Response response = await _service.GetFile(id);

            if (response.Status == HttpStatusCode.OK && response.FileStream != null)
            {
                Response.Headers.Append(
                    "Content-Disposition",
                    new ContentDisposition
                    {
                        FileName = response.Message,
                        Inline = true // false = prompt the user for downloading; true = browser to try to show the file inline
                    }.ToString()
                );

                return File(response.FileStream, response.ContentType);
            }
            else
            {
                return NotFound();
            }
        }

        [HttpGet("{id}/eaf")]
        public IActionResult GetEaf([FromRoute] int id)
        {
            Mediafile? mf = _service.GetAsync(id, new CancellationToken()).Result;
            string response = mf != null ? _service.EAF(mf) : "";

            return Ok(response);
        }

        [HttpDelete("{id}/file")]
        public async Task<IActionResult> DeleteFile([FromRoute] int id)
        {
            S3Response response = await _service.DeleteFile(id);
            return response.Status is HttpStatusCode.OK or HttpStatusCode.NoContent ? Ok() : NotFound();
        }


        [HttpGet("wbt")]
        public async Task<IActionResult> WBTUpdateAsync()
        {
            return Ok(await _service.WBTUpdate());
        }
        //this is not called from within apm.  This is a testing/fixing method.
        [AllowAnonymous]
        [HttpPatch("{id}/publish")]
        public async Task<IActionResult> PublishMediafileAsync([FromRoute] int id)
        {
            try
            {
                Mediafile? result = await _service.PublishM(id);
                return result == null ? Problem(detail: "Mediafile not found", statusCode: (int)HttpStatusCode.NotFound) : (IActionResult)Ok(result);
            }
            catch (Exception ex)
            {
                return Problem(detail: ex.Message, statusCode: (int)HttpStatusCode.InternalServerError);
            }
        }

        // Stitch the ready-to-share audio of every passage in a chapter into a new "chapter" mediafile.
        // Without force, fails (400, with the list of missing passages) unless every passage is ready to share.
        // The mediafile is created now; the file is built asynchronously (apmPublish -> apm-ffmpeg).
        [HttpPost("chapter/{planId}/{book}/{chapter}")]
        public async Task<IActionResult> ChapterAudioAsync([FromRoute] int planId, [FromRoute] string book, [FromRoute] int chapter, [FromQuery] bool force = false)
        {
            try
            {
                Repositories.ChapterAudioResult result = await _service.QueueChapterAudio(planId, book, chapter, force);
                return Ok(new
                {
                    id = result.Mediafile.Id,
                    s3File = result.Mediafile.S3File,
                    versionNumber = result.Mediafile.VersionNumber,
                    included = result.IncludedCount,
                    published = result.Published,
                    publishedAs = result.Mediafile.PublishedAs,
                    missing = result.Missing,
                });
            }
            catch (Repositories.ChapterAudioException ex)
            {
                return StatusCode(ex.StatusCode, new { message = ex.Message, missing = ex.Missing });
            }
        }

        [AllowAnonymous]
        [HttpPatch("{id}/fileinfo/{filesize}/{duration}")]
        public async Task<IActionResult> UpdateFileInformationAsync(
            [FromRoute] int id,
            [FromRoute] long filesize,
            [FromRoute] decimal duration
        )
        {
            Mediafile? mf = await _service.UpdateFileInfoAsync(id, filesize, duration);
            return mf != null ? Ok(mf) : NotFound();
        }

        [HttpGet("{id}/noiseremoval")]
        public async Task<IActionResult> NoiseRemovalAsync([FromRoute] int id)
        {
            Mediafile? mf = await _service.NoiseRemovalAsync(id);
            return mf != null ? Ok(mf) : NotFound();
        }

        [HttpGet("{id}/noiseremoval/{taskId}")]
        public async Task<IActionResult> NoiseRemovalStatusAsync([FromRoute] int id, [FromRoute] string taskId)
        {
            Mediafile? mf = await _service.NoiseRemovalStatusAsync(id, taskId);
            //probably need to have a status or class returned...
            return Ok(mf);
        }

        [HttpPost("{id}/voiceconversion")]
        public async Task<IActionResult> VoiceConversionAsync([FromRoute] int id, [FromBody] FileUrlRequest request)
        {
            if (string.IsNullOrEmpty(request.FileUrl))
            {
                return BadRequest("File URL is missing.");
            }
            Mediafile? mf = await _service.VoiceConversion(id,request.FileUrl );
            return mf != null ? Ok(mf) : NotFound();
        }

        [HttpGet("{id}/voiceconversion/{taskId}")]
        public async Task<IActionResult> VoiceConversionStatusAsync([FromRoute] int id, [FromRoute] string taskId)
        {
            Mediafile? mf = await _service.VoiceConversionStatus(id, taskId);
            return Ok(mf);
        }
        [HttpPost("{id}/transcription/{iso}/{romanize}")]
        public async Task<IActionResult> TranscriptionAsync([FromRoute] int id, [FromRoute] string iso, [FromRoute] string romanize)
        {
            if (!bool.TryParse(romanize, out bool roman))
                throw new ArgumentException("Invalid romanize");
            Mediafile? mf = await _service.Transcription(id, iso,  roman, null);
            return mf != null ? Ok(mf) : NotFound();
        }
        [HttpPost("{id}/transcription/{iso}/{romanize}/{method}")]
        public async Task<IActionResult> TranscriptionAsync([FromRoute] int id, [FromRoute] string iso, [FromRoute] string romanize, [FromRoute] string method, [FromQuery] bool phonetic = false)
        {
            if (!bool.TryParse(romanize, out bool roman))
                roman = false;
            Mediafile? mf = await _service.Transcription(id, iso,  roman, method, phonetic);
            return mf != null ? Ok(mf) : NotFound();
        }

        [HttpGet("{id}/transcription/{taskId}")]
        public async Task<IActionResult> TranscriptionStatusAsync([FromRoute] int id, [FromRoute] string taskId, [FromQuery] bool phonetic = false)
        {
            Mediafile? mf = await _service.TranscriptionStatus(id, taskId, phonetic);
            return Ok(mf);
        }
    }
}
