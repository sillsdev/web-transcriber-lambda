using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Resources;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;

namespace SIL.Transcriber.Repositories
{
    public class MediareplacementRepository(
        ITargetedFields targetedFields,
        AppDbContextResolver contextResolver,
        IResourceGraph resourceGraph,
        IResourceFactory resourceFactory,
        IEnumerable<IQueryConstraintProvider> constraintProviders,
        ILoggerFactory loggerFactory,
        IResourceDefinitionAccessor resourceDefinitionAccessor,
        CurrentUserRepository currentUserRepository,
        PlanRepository planRepository,
        ProjectRepository projectRepository,
        PassageRepository passageRepository
        ) : BaseRepository<Mediareplacement>(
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
        readonly private PlanRepository PlanRepository = planRepository;
        readonly private ProjectRepository ProjectRepository = projectRepository;
        readonly private PassageRepository PassageRepository = passageRepository;

        public Mediareplacement? Get(int id)
        {
            return dbContext.Mediareplacements.SingleOrDefault(p => p.Id == id);
        }

        private IQueryable<Mediareplacement> UsersMediareplacements(IQueryable<Mediareplacement> entities, IQueryable<Passage>? passages = null)
        {
            passages ??= PassageRepository.UsersPassages(dbContext.Passages);
            return entities.Join(passages, m => m.PassageId, p => p.Id, (m, p) => m);
        }

        public IQueryable<Mediareplacement> ProjectsMediareplacements(IQueryable<Mediareplacement> entities, string idlist)
        {
            IQueryable<Project> projects = ProjectRepository.FromIdList(dbContext.Projects, idlist);
            IQueryable<Passage> passages = PassageRepository.UsersPassages(dbContext.Passages, projects);

            return UsersMediareplacements(entities, passages);
        }
        #region Overrides
        public override IQueryable<Mediareplacement> FromProjectList(
            IQueryable<Mediareplacement>? entities,
            string idList
        )
        {
            return ProjectsMediareplacements(entities ?? GetAll(), idList);
        }

        public override IQueryable<Mediareplacement> FromCurrentUser(
            IQueryable<Mediareplacement>? entities = null
        )
        {
            return UsersMediareplacements(entities ?? GetAll());
        }
        #endregion
    }
}
