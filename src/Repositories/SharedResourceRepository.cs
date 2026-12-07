using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Resources;
using Microsoft.EntityFrameworkCore;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
namespace SIL.Transcriber.Repositories;

public class SharedResourceRepository(
    ITargetedFields targetedFields,
    AppDbContextResolver contextResolver,
    IResourceGraph resourceGraph,
    IResourceFactory resourceFactory,
    IEnumerable<IQueryConstraintProvider> constraintProviders,
    ILoggerFactory loggerFactory,
    IResourceDefinitionAccessor resourceDefinitionAccessor,
    CurrentUserRepository currentUserRepository,
        MediafileRepository mediafileRepository
    ) : BaseRepository<Sharedresource>(
        targetedFields,
        contextResolver,
        resourceGraph,
        resourceFactory,
        constraintProviders,
        loggerFactory,
        resourceDefinitionAccessor,
        currentUserRepository
        )
{
    readonly private MediafileRepository MediafileRepository = mediafileRepository;
    public override async Task UpdateAsync(Sharedresource resourceFromRequest, Sharedresource resourceFromDatabase, CancellationToken cancellationToken)
    {
        await PublishTitle(resourceFromRequest, resourceFromDatabase);
        await base.UpdateAsync(resourceFromRequest, resourceFromDatabase, cancellationToken);
    }
    //what saving a shared resource publishes - online, and from a sync file
    public async Task PublishTitle(Sharedresource resource, Sharedresource? fromDatabase = null)
    {
        int? titleMedia = resource.TitleMediafileId ?? fromDatabase?.TitleMediafileId;
        if (titleMedia != null) //always do titles
            await MediafileRepository.PublishTitle((int)titleMedia, null, resource);
    }
    public IQueryable<Sharedresource> UsersSharedResources(IQueryable<Sharedresource> entities)
    {   //send them all
        return CurrentUser == null ? entities.Where(e => e.Id == -1) : entities;
    }

#pragma warning disable IDE0060
    public IQueryable<Sharedresource> ProjectSharedResources(
    IQueryable<Sharedresource> entities,
        string projectid
    )
    {
        //Logger.LogInformation("ProjectSharedResources called with projectid {projectid}", projectid);
        //TODO get where (clusterid is null) + (clusterid is set and my org is in the cluster)
        return entities;
    }
#pragma warning restore IDE0060

    public IQueryable<Sharedresource> GetMine()
    {
        return FromCurrentUser().Include(o => o.ArtifactCategory).Include(o => o.Passage);
    }

    #region Overrides
    public override IQueryable<Sharedresource> FromCurrentUser(
        IQueryable<Sharedresource>? entities = null
    )
    {
        return UsersSharedResources(entities ?? GetAll());
    }

    public override IQueryable<Sharedresource> FromProjectList(
        IQueryable<Sharedresource>? entities,
        string idList
    )
    {
        return ProjectSharedResources(entities ?? GetAll(), idList);
    }
    #endregion
}

