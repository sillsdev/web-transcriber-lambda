using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Middleware;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Repositories;
using JsonApiDotNetCore.Resources;
using SIL.Transcriber.Models;
using SIL.Transcriber.Repositories;

namespace SIL.Transcriber.Services
{
    public class MediareplacementService(
        IResourceRepositoryAccessor repositoryAccessor,
        IQueryLayerComposer queryLayerComposer,
        IPaginationContext paginationContext,
        IJsonApiOptions options,
        ILoggerFactory loggerFactory,
        IJsonApiRequest request,
        IResourceChangeTracker<Mediareplacement> resourceChangeTracker,
        IResourceDefinitionAccessor resourceDefinitionAccessor,
        MediareplacementRepository repository
        ) : BaseArchiveService<Mediareplacement>(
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
        private MediareplacementRepository MyRepository { get; set; } = repository;

        public async Task<Mediareplacement?> Undelete(int id)
        {
            Mediareplacement? p = MyRepository.Get(id);
            if (p == null)
                return null;
            p.Archived = false;
            return await base.UpdateArchivedAsync(id, p, new CancellationToken());
        }
    }
}
