using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Services;
using Microsoft.AspNetCore.Mvc;
using SIL.Transcriber.Models;
using SIL.Transcriber.Services;
using System.Net;

namespace SIL.Transcriber.Controllers
{
    public class MediareplacementsController(
        ILoggerFactory loggerFactory,
        IJsonApiOptions options,
        IResourceGraph resourceGraph,
        IResourceService<Mediareplacement, int> resourceService,
        ICurrentUserContext currentUserContext,
        UserService userService
        ) : BaseController<Mediareplacement>(
            loggerFactory,
            options,
            resourceGraph,
            resourceService,
            currentUserContext,
            userService
            )
    {
        private readonly MediareplacementService _service = (MediareplacementService)resourceService;

        [HttpPatch("{id}/undelete")]
        public async Task<IActionResult> UndeleteAsync([FromRoute] int id)
        {
            Mediareplacement? result = await _service.Undelete(id);
            return result == null ? Problem(detail: "Mediareplacement not found", statusCode: (int)HttpStatusCode.NotFound) : Ok(result);
        }
    }
}
