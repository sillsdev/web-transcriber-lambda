using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Middleware;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Repositories;
using JsonApiDotNetCore.Resources;
using Newtonsoft.Json.Linq;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Repositories;
using SIL.Transcriber.Utility;
using static SIL.Transcriber.Utility.ResourceHelpers;

namespace SIL.Transcriber.Services
{
    public class InvitationService(
        IResourceRepositoryAccessor repositoryAccessor,
        IQueryLayerComposer queryLayerComposer,
        IPaginationContext paginationContext,
        IJsonApiOptions options,
        ILoggerFactory loggerFactory,
        IJsonApiRequest request,
        IResourceChangeTracker<Invitation> resourceChangeTracker,
        IResourceDefinitionAccessor resourceDefinitionAccessor,
        GroupMembershipService groupMembershipService,
        CurrentUserRepository currentUserRepository,
        OrganizationService organizationService,
        OrganizationRepository organizationRepository,
        UserRepository userRepository,
        InvitationRepository repository,
        AppDbContextResolver contextResolver,
        IHttpContextAccessor httpContextAccessor
        ) : BaseService<Invitation>(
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
        readonly private OrganizationRepository OrganizationRepository = organizationRepository;
        readonly private OrganizationService OrganizationService = organizationService;
        readonly private GroupMembershipService GroupMembershipService = groupMembershipService;
        readonly private UserRepository UserRepository = userRepository;
        public CurrentUserRepository CurrentUserRepository { get; } = currentUserRepository;
        readonly private AppDbContext dbContext = (AppDbContext)contextResolver.GetContext();
        readonly private HttpContext? HttpContext = httpContextAccessor.HttpContext;

        //only the person invited may change an invitation (accept it) - online, and from a sync file
        public static bool IsInvitee(string? invitationEmail, User? currentUser) =>
            (invitationEmail ?? "").Equals(currentUser?.Email ?? "", StringComparison.CurrentCultureIgnoreCase);

        //accepting: the user joins the org (and its all-users group) with the invitation's roles, and the group
        //the request names - online, and from a sync file
        public static void Accept(AppDbContext dbContext, HttpContext? HttpContext, User currentUser, Organization org,
            Invitation invitation, Invitation request)
        {
            OrganizationService.JoinOrg(
                dbContext,
                HttpContext,
                org,
                currentUser,
                (RoleName)invitation.RoleId,
                (RoleName)invitation.AllUsersRoleId
            );
            if (request.GroupId != null)
            {
                request.GroupRoleId ??= (int)RoleName.Transcriber;
                _ = GroupMembershipService.JoinGroup(
                    dbContext,
                    HttpContext,
                    currentUser.Id,
                    (int)request.GroupId,
                    (RoleName)request.GroupRoleId
                );
            }
        }

        private static string BuildEmailBody(dynamic strings, Invitation entity)
        {
            //localize...
            string app = strings["App"] ?? "missing App: Audio Project Manager";
            string invite = strings["Invitation"] ?? "missing Invitation: has invited you to join";
            string instructions =
                strings["Instructions"]
                ?? "missing Instructions: Please click the following link to accept the invitation.";
            string SILorg = strings["SILOrg"] ?? "missing SILOrg: SIL Global";
            string questions = strings["Questions"] ?? "missing Questions: Questions? Contact ";
            string join = strings["Join"] ?? "missing Join: Join ";

            string link = entity.LoginLink + "?inviteId=" + entity.Id;

            string html = LoadResource("invitation.html");

            return html.Replace("{{App}}", app)
                .Replace(
                    "{Invitation}",
                    string.Format(
                        "{0} {1} '{2}'.",
                        entity.InvitedBy,
                        invite,
                        entity.Organization.Name
                    )
                )
                .Replace("{{Instructions}}", instructions)
                .Replace("{Button}", join + ' ' + entity.Organization.Name) //TODO
                .Replace("{Link}", link)
                .Replace("{Questions}", questions + ' ' + entity.InvitedBy)
                .Replace("{Year}", DateTime.Today.Year.ToString())
                .Replace("{{SIL}}", SILorg);
        }

        //the invitation must be saved (its id is in the link) with its Organization loaded
        public static async Task SendInvitationEmailAsync(Invitation entity)
        {
            dynamic strings = JObject.Parse(string.IsNullOrEmpty(entity.Strings) ? "{}" : entity.Strings);
            string subject =
                strings["Subject"] ?? "missing subject: Audio Project Manager Invitation";
            await Email.SendEmailAsync(
                entity.Email ?? "",
                subject,
                BuildEmailBody(strings, entity)
            );
        }

        public override async Task<Invitation?> CreateAsync(
            Invitation entity,
            CancellationToken cancellationToken
        )
        {
            if (entity.Organization == null)
                throw new Exception("Organization must be set");
            try
            {
                _ = JObject.Parse(entity.Strings);

                Invitation? dbentity = await base.CreateAsync(entity, cancellationToken);
                if (dbentity == null)
                    return null;
                dbentity.Strings = entity.Strings;
                dbentity.Organization ??= entity.Organization;
                await SendInvitationEmailAsync(dbentity);
                return dbentity;
            }
            catch (Exception ex)
            {
                Console.WriteLine("The email was not sent so invitation was deleted.");
                Console.WriteLine("Error message: " + ex.Message);
                throw new Exception(
                    "The email was not sent so invitation was deleted.\n" + ex.Message
                );
            }
        }

        public override async Task<Invitation?> UpdateAsync(
            int id,
            Invitation entity,
            CancellationToken cancellationToken
        )
        {
            User? currentUser = CurrentUserRepository.GetCurrentUser();
            Invitation? oldentity = GetAsync(id, cancellationToken).Result;
            if (oldentity == null)
                return null;

            //verify current user is logged in with invitation email
            if (!IsInvitee(entity.Email ?? oldentity.Email, currentUser))
            {
                throw new System.Exception(
                    "Unauthorized.  User must be logged in with invitation email: "
                        + oldentity?.Email
                        + "  Currently logged in as "
                        + currentUser?.Email
                );
            }
            Organization? org;
            if (
                currentUser != null
                && entity.Accepted
                && !oldentity.Accepted
                && (
                    org = OrganizationRepository
                        .Get()
                        .Where(o => o.Id == oldentity.OrganizationId)
                        .FirstOrDefault()
                ) != null
            )
            {
                //add the user to the org
                Accept(dbContext, HttpContext, currentUser, org, oldentity, entity);
                //update the user so all other users in the new org get the user downloaded with the next datachange
                UserRepository.Refresh(currentUser);
            }
            //updateAsync now returns null if no changes were actually made :/
            return await base.UpdateAsync(id, entity, cancellationToken) ?? entity;
        }
    }
}
