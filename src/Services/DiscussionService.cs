using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Middleware;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Repositories;
using JsonApiDotNetCore.Resources;
using SIL.Transcriber.Models;
using SIL.Transcriber.Repositories;

namespace SIL.Transcriber.Services
{
    public class DiscussionService(
        IResourceRepositoryAccessor repositoryAccessor,
        IQueryLayerComposer queryLayerComposer,
        IPaginationContext paginationContext,
        IJsonApiOptions options,
        ILoggerFactory loggerFactory,
        IJsonApiRequest request,
        IResourceChangeTracker<Discussion> resourceChangeTracker,
        IResourceDefinitionAccessor resourceDefinitionAccessor,
        CurrentUserRepository currentUserRepository,
        DiscussionRepository repository
        ) : BaseArchiveService<Discussion>(
            repositoryAccessor,
            queryLayerComposer,
            paginationContext,
            options,
            loggerFactory,
            request,
            resourceChangeTracker,
            resourceDefinitionAccessor,
            repository
            )
    {
        private readonly CurrentUserRepository CurrentUserRepository = currentUserRepository;

        //a new discussion is the current user's unless it says otherwise - online, and from a sync file
        public static void ApplyCreateRules(Discussion resource, User? currentUser) =>
            resource.CreatorUserId ??= currentUser?.Id;

        public override async Task<Discussion?> CreateAsync(
                                    Discussion resource,
                                    CancellationToken cancellationToken
                                )
        {
            ApplyCreateRules(resource, CurrentUserRepository.GetCurrentUser());
            return await base.CreateAsync(resource, cancellationToken);
        }
    }
}
