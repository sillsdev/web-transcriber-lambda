using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Queries.Expressions;
using JsonApiDotNetCore.Resources.Annotations;
using JsonApiDotNetCore.Resources;
using Microsoft.EntityFrameworkCore;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Utility.Extensions.JSONAPI;

namespace SIL.Transcriber.Repositories
{
    public class UserRepository(
        ITargetedFields targetedFields,
        AppDbContextResolver contextResolver,
        IResourceGraph resourceGraph,
        IResourceFactory resourceFactory,
        IEnumerable<IQueryConstraintProvider> constraintProviders,
        ILoggerFactory loggerFactory,
        CurrentUserRepository currentUserRepository,
        IResourceDefinitionAccessor resourceDefinitionAccessor,
        OrganizationMembershipRepository orgmemRepository
        ) : BaseRepository<User>(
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
        readonly private OrganizationMembershipRepository OrgMemRepository = orgmemRepository;

        public IQueryable<User> OrgMemUsers(
            IQueryable<User> entities,
            IQueryable<Organizationmembership> orgmems
        )
        {
            IQueryable<User>? mems = entities.Where(e=> !e.Archived).Join(
                orgmems,
                u => u.Id,
                om => om.UserId,
                (u, om) => u
            );
            //add groupby and select because once we join with om, we duplicate users
            entities = mems.ToList().GroupBy(u => u.Id).Select(g => g.First()).AsAsyncQueryable();
            if (entities.Any() || CurrentUser == null)
                return entities;
            List<User> justMe = [CurrentUser];
            return justMe.AsAsyncQueryable();
        }

        public IQueryable<User> UsersUsers(IQueryable<User> entities)
        {
            //always give me all users in that org
            return CurrentUser == null
                ? entities.Where(e => e.Id == -1)
                : OrgMemUsers(
                entities,
                dbContext.Organizationmemberships.Where(
                    om => CurrentUser.OrganizationIds.Contains(om.OrganizationId)
                )
            );
        }

        public IQueryable<User> ProjectUsers(IQueryable<User> entities, string projectid)
        {
            IQueryable<Organizationmembership> orgmems =
                OrgMemRepository.ProjectOrganizationMemberships(
                    dbContext.Organizationmemberships,
                    projectid
                );
            return OrgMemUsers(entities, orgmems);
        }

        #region Overrides
        protected override IQueryable<User> ApplyQueryLayer(QueryLayer layer)
        {
            //a duplicate (same email) logging in looks itself up by its own auth0 id:
            //that comparison means the user it was merged into, which is the user the api acts as.
            //Only that comparison changes - the rest of the filter (not, or, other users) keeps its meaning.
            User? currentUser = CurrentUser;
            if (currentUser != null && layer.Filter != null)
                layer.Filter = (FilterExpression)new LoginToCurrentUser(
                    layer.ResourceType.GetAttributeByPublicName(FilterConstants.AUTH0ID),
                    layer.ResourceType.GetAttributeByPublicName(FilterConstants.ID),
                    CurrentUserRepository.LoginAuth0Id, currentUser.Id).Visit(layer.Filter, null)!;
            return base.ApplyQueryLayer(layer);
        }

        private sealed class LoginToCurrentUser(AttrAttribute auth0Id, AttrAttribute id, string login, int userId)
            : QueryExpressionRewriter<object?>
        {
            public override QueryExpression? VisitComparison(ComparisonExpression expression, object? argument)
            {
                return expression.Operator == ComparisonOperator.Equals
                    && expression.Left is ResourceFieldChainExpression { Fields: [AttrAttribute field] } && field.Equals(auth0Id)
                    && expression.Right is LiteralConstantExpression { TypedValue: string value } && value == login
                    ? new ComparisonExpression(ComparisonOperator.Equals,
                        new ResourceFieldChainExpression(id), new LiteralConstantExpression(userId))
                    : base.VisitComparison(expression, argument);
            }
        }

        public override IQueryable<User> FromCurrentUser(IQueryable<User>? entities = null)
        {
            return UsersUsers(entities ?? GetAll());
        }

        public override IQueryable<User> FromProjectList(IQueryable<User>? entities, string idList)
        {
            return ProjectUsers(entities ?? GetAll(), idList);
        }

        #endregion

        public void Refresh(User u)
        {
            User? local = dbContext
                .Set<User>()
                .Local.FirstOrDefault(entry => entry.Id.Equals(u.Id));

            // check if local is not null
            if (local != null)
            {
                dbContext.Entry(local).State = EntityState.Detached;
            }
            else
            {
                local = u;
            }
            local.LastModifiedOrigin = "refresh"; //this will get overwritten but just change something to force a save
            _ = dbContext.Update(local);
            _ = dbContext.SaveChanges();
        }
    }
}
