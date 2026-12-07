using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Middleware;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Repositories;
using JsonApiDotNetCore.Resources;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Repositories;
using SIL.Transcriber.Utility;

namespace SIL.Transcriber.Services
{
    public class OrganizationService(
        IHttpContextAccessor httpContextAccessor,
        IResourceRepositoryAccessor repositoryAccessor,
        IQueryLayerComposer queryLayerComposer,
        IPaginationContext paginationContext,
        IJsonApiOptions options,
        ILoggerFactory loggerFactory,
        IJsonApiRequest request,
        IResourceChangeTracker<Organization> resourceChangeTracker,
        IResourceDefinitionAccessor resourceDefinitionAccessor,
        OrganizationRepository repository,
        GroupMembershipService groupMembershipService,
        AppDbContextResolver contextResolver
        ) : BaseArchiveService<Organization>(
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
        public GroupMembershipService GroupMembershipService { get; } = groupMembershipService;
        readonly private HttpContext? HttpContext = httpContextAccessor.HttpContext;
        protected readonly AppDbContext dbContext = (AppDbContext)contextResolver.GetContext();

        public bool AnyPublished(int id)
        {
            return ((OrganizationRepository)Repo).AnyPublished(id);
        }
        //a user's membership in an org is only made once - joining online, and from a sync file
        public static System.Linq.Expressions.Expression<Func<Organizationmembership, bool>> SameMembership(int orgId, int userId) =>
            om => om.OrganizationId == orgId && om.UserId == userId;

        public void JoinOrg(Organization entity, User user, RoleName orgRole, RoleName groupRole)
        {
            JoinOrg(dbContext, HttpContext, entity, user, orgRole, groupRole);
        }

        public static void JoinOrg(AppDbContext dbContext, HttpContext? HttpContext, Organization entity, User user, RoleName orgRole, RoleName groupRole)
        {
            Group? allGroup = dbContext.Groups
                .Where(g => g.AllUsers && g.OwnerId == entity.Id)
                .FirstOrDefault();

            HttpContext?.SetFP("api join org");
            Organizationmembership? membership = dbContext.Organizationmemberships
                .Where(SameMembership(entity.Id, user.Id))
                .FirstOrDefault();
            if (user == null)
                return;
            if (membership == null)
            {
                membership = new Organizationmembership
                {
                    User = user,
                    UserId = user.Id,
                    Organization = entity,
                    OrganizationId = entity.Id,
                    RoleId = (int)orgRole
                };
                _ = dbContext.Organizationmemberships.Add(membership);
                //dbContext.SaveChanges();
            }
            else
            {
                if (membership.Archived || membership.RoleName != orgRole)
                {
                    membership.RoleId = (int)orgRole;
                    membership.Archived = false;
                    _ = dbContext.Organizationmemberships.Update(membership);
                    //dbContext.SaveChanges();
                }
            }
            if (allGroup != null)
            {
                _ = GroupMembershipService.JoinGroup(dbContext, HttpContext, user.Id, allGroup.Id, groupRole);
            }
        }
    }
}
