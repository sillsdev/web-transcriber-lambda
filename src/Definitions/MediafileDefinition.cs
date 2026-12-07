using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Middleware;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Services;
using SIL.Transcriber.Utility;

namespace SIL.Transcriber.Definitions
{
    public class MediafileDefinition(
        IResourceGraph resourceGraph,
        ILoggerFactory loggerFactory,
        IJsonApiRequest Request,
        AppDbContext appDbContext,
         MediafileService mediafileService
        ) : BaseDefinition<Mediafile>(resourceGraph, loggerFactory, Request)
    {
        private readonly AppDbContext AppDbContext = appDbContext;
        private readonly MediafileService MediafileService = mediafileService;

        public override async Task OnWritingAsync(
            Mediafile resource,
            WriteOperationKind writeOperation,
            CancellationToken cancellationToken
        )
        {
            if (writeOperation == WriteOperationKind.CreateResource)
                ApplyCreateRules(AppDbContext, resource, resource.Passage?.Id);
            else
                await PublishOnUpdate(MediafileService, resource);
            await base.OnWritingAsync(resource, writeOperation, cancellationToken);
        }

        //what every new recording gets - online, and from a sync (.itf) file
        public static void ApplyCreateRules(AppDbContext AppDbContext, Mediafile resource, int? passageId)
        {
            resource.VersionNumber ??= 1;
            resource.Link ??= false;
            resource.Transcriptionstate ??= "transcribeReady";
            resource.PublishTo ??= PublishDestinations.None;
            if (resource.ResourcePassageId == null)
            {
                if (passageId > 0)
                {
                    Mediafile? mfs = AppDbContext.Mediafiles
                        .Where(mf => mf.PassageId == passageId && !mf.Archived)
                        .ToList()
                        .Where(mf => mf.ArtifactTypeId == resource.ArtifactTypeId) //mf.IsVernacular)
                        .OrderBy(m => m.VersionNumber)
                        .LastOrDefault();
                    if (mfs != null)
                    {
                        resource.VersionNumber = mfs.VersionNumber + 1;
                    }
                }
            }
            else
            {
                //pick the highest version media of the resource per passage
                Mediafile? sourcemediafile = AppDbContext.Mediafiles
                    .Where(x =>
                            x.PassageId == resource.ResourcePassageId
                            && x.ReadyToShare
                            && !x.Archived
                    )
                    .OrderByDescending(m => m.VersionNumber)
                    .FirstOrDefault();
                resource.AudioUrl = sourcemediafile?.AudioUrl;
                resource.S3File = sourcemediafile?.S3File;
            }
            if (passageId > 0 && resource.EafUrl != null)
            {
                //create a passage state change with this info
                Passagestatechange psc =
                    new()
                    {
                        PassageId = passageId.Value,
                        State = "",
                        Comments = resource.EafUrl
                    };

                _ = AppDbContext.Passagestatechanges.Add(psc);
                resource.EafUrl = "";
            }
        }

        //every change to a recording that is ready to share publishes it - online, and from a sync file
        public static async Task PublishOnUpdate(MediafileService MediafileService, Mediafile resource)
        {
            if (resource.ReadyToShare)
            { //&& AppDbContext.Mediafiles.Any(s => s.Id == resource.Id && !s.ReadyToShare))
                await MediafileService.Publish(resource, resource.PublishTo ?? PublishDestinations.Public); //PublishMediafile(writeOperation, MediafileService, resource.PublishTo ?? PublishDestinations.Public, resource.Id);
            }
        }
    }
}
