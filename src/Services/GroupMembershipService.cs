using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Middleware;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Repositories;
using JsonApiDotNetCore.Resources;
using Microsoft.EntityFrameworkCore;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Repositories;
using SIL.Transcriber.Utility;

namespace SIL.Transcriber.Services
{
    public class GroupMembershipService(
        IResourceRepositoryAccessor repositoryAccessor,
        IQueryLayerComposer queryLayerComposer,
        IPaginationContext paginationContext,
        IJsonApiOptions options,
        ILoggerFactory loggerFactory,
        IJsonApiRequest request,
        IResourceChangeTracker<Groupmembership> resourceChangeTracker,
        IResourceDefinitionAccessor resourceDefinitionAccessor,
        GroupMembershipRepository repository,
        IHttpContextAccessor httpContextAccessor,
        AppDbContextResolver contextResolver
        ) : BaseArchiveService<Groupmembership>(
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
        readonly private HttpContext? HttpContext = httpContextAccessor.HttpContext;
        private readonly AppDbContext dbContext = (AppDbContext)contextResolver.GetContext();

        public override async Task<Groupmembership?> CreateAsync(
            Groupmembership entity,
            CancellationToken cancellationToken
        )
        {
            Groupmembership? newEntity = Repo.Get()
                .Include(gm => gm.User)
                .Include(gm => gm.Group)
                .Include(gm => gm.Role)
                .Include(gm => gm.LastModifiedByUser)
                .Where(Same(entity.Group.Id, entity.User.Id))
                .FirstOrDefault();
            if (newEntity == null)
                newEntity = await base.CreateAsync(entity, cancellationToken);
            else
            {
                if (newEntity.Archived)
                {
                    newEntity.Archived = false;
                    _ = await base.UpdateArchivedAsync(newEntity.Id, newEntity, cancellationToken);
                }
            }
            return newEntity;
        }

        //a user's membership in a group is only made once - online, and from a sync file
        public static System.Linq.Expressions.Expression<Func<Groupmembership, bool>> Same(int groupId, int userId) =>
            gm => gm.GroupId == groupId && gm.UserId == userId;

        public Groupmembership? JoinGroup(int UserId, int groupId, RoleName groupRole)
        {
            return JoinGroup(dbContext, HttpContext, UserId, groupId, groupRole);
        }

        public static Groupmembership? JoinGroup(AppDbContext dbContext, HttpContext? HttpContext, int UserId, int groupId, RoleName groupRole)
        {
            Group? group = dbContext.Groups.Where(g => g.Id == groupId).FirstOrDefault();
            if (group?.Archived ?? true)
                return null;
            Groupmembership? groupmembership = dbContext.Groupmemberships
                .Where(Same(groupId, UserId))
                .FirstOrDefault();
            if (groupmembership == null)
            {
                HttpContext?.SetFP("api joingroup");
                groupmembership = new Groupmembership
                {
                    GroupId = groupId,
                    UserId = UserId,
                    RoleId = (int)groupRole,
                };
                _ = dbContext.Groupmemberships.Add(groupmembership);
                //dbContext.SaveChanges();
            }
            else if (groupmembership.Archived)
            {
                groupmembership.Archived = false;
                _ = dbContext.Groupmemberships.Update(groupmembership);
                //dbContext.SaveChanges();
            }
            return groupmembership;
        }
    }
}
