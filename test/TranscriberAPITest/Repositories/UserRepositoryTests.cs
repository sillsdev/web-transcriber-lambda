using Auth0.ManagementApi;
using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Queries.Expressions;
using JsonApiDotNetCore.Resources;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using SIL.Paratext.Models;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Repositories;
using SIL.Transcriber.Services;
using Xunit;
using Organization = SIL.Transcriber.Models.Organization;

namespace TranscriberAPI.Tests.Repositories;

public class UserRepositoryTests
{
    private const string DupAuth0Id = "oauth2|Paratext-Transcriber|dup";
    private const string TeammateAuth0Id = "google-oauth2|teammate";

    [Fact]
    public async Task Auth0IdFilter_ForMergedDuplicate_ReturnsOldestUser()
    {
        Assert.Equal(new[] { 1 }, await FindUsers(Auth0Is(DupAuth0Id)));
    }

    [Fact]
    public async Task Auth0IdFilter_ForSomeoneElse_IsNotTheCurrentUser()
    {
        Assert.Equal(new[] { 3 }, await FindUsers(Auth0Is(TeammateAuth0Id)));
    }

    [Fact]
    public async Task Auth0IdFilter_KeepsTheRestOfTheFilter()
    {
        // not(me) excludes the user it was merged into (the duplicate row itself is listed as it is in any team list)
        int[] notMe = await FindUsers(new NotExpression(Auth0Is(DupAuth0Id)));
        Assert.DoesNotContain(1, notMe);
        Assert.Contains(3, notMe);
        // or(me, teammate) finds both
        Assert.Equal(new[] { 1, 3 }, await FindUsers(new LogicalExpression(LogicalOperator.Or, Auth0Is(DupAuth0Id), Auth0Is(TeammateAuth0Id))));
    }

    private static ComparisonExpression Auth0Is(string auth0Id) => new(
        ComparisonOperator.Equals,
        new ResourceFieldChainExpression(UserType.GetAttributeByPublicName("auth0-id")),
        new LiteralConstantExpression(auth0Id));

    private static ResourceType UserType { get; } = new ServiceCollection().AddLogging()
        .AddSingleton(CreateDbContext(DupAuth0Id))
        .AddJsonApi<AppDbContext>().BuildServiceProvider()
        .GetRequiredService<IResourceGraph>().GetResourceType<User>();

    // the duplicate (DupAuth0Id) is logged in; it was merged into user 1. User 3 is a teammate in the same organization.
    private static async Task<int[]> FindUsers(FilterExpression filter)
    {
        using AppDbContext dbContext = CreateDbContext(DupAuth0Id);
        dbContext.Users.AddRange(
            new User { Id = 1, Email = "same@example.com", ExternalId = "google-oauth2|oldest" },
            new User { Id = 2, Email = "same@example.com", ExternalId = DupAuth0Id },
            new User { Id = 3, Email = "teammate@example.com", ExternalId = TeammateAuth0Id });
        dbContext.Organizations.Add(new Organization { Id = 10, Name = "Team" });
        //the duplicate's copy of a membership the oldest user already had is archived by the merge
        dbContext.Organizationmemberships.AddRange(
            new Organizationmembership { Id = 100, UserId = 1, OrganizationId = 10 },
            new Organizationmembership { Id = 101, UserId = 2, OrganizationId = 10, Archived = true },
            new Organizationmembership { Id = 102, UserId = 3, OrganizationId = 10 });
        dbContext.SaveChanges();
        (UserRepository repository, ResourceType userType) = CreateRepository(dbContext, DupAuth0Id);

        IReadOnlyCollection<User> users = await repository.GetAsync(new QueryLayer(userType) { Filter = filter }, CancellationToken.None);
        return [.. users.Select(u => u.Id).Order()];
    }

    private static AppDbContext CreateDbContext(string auth0Id)
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"user-repository-{Guid.NewGuid():N}")
            .Options;

        return new AppDbContext(options, new TestCurrentUserContext(auth0Id), new HttpContextAccessor(), LoggerFactory.Create(_ => { }));
    }

    private static (UserRepository, ResourceType) CreateRepository(AppDbContext dbContext, string auth0Id)
    {
        ILoggerFactory loggerFactory = LoggerFactory.Create(_ => { });
        IServiceProvider services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(dbContext)
            .AddJsonApi<AppDbContext>()
            .BuildServiceProvider()
            .CreateScope().ServiceProvider;
        IResourceGraph resourceGraph = services.GetRequiredService<IResourceGraph>();
        AppDbContextResolver resolver = new(dbContext);
        ITargetedFields targetedFields = services.GetRequiredService<ITargetedFields>();
        IResourceFactory resourceFactory = services.GetRequiredService<IResourceFactory>();
        IResourceDefinitionAccessor definitionAccessor = services.GetRequiredService<IResourceDefinitionAccessor>();
        CurrentUserRepository currentUserRepository = new(new HttpContextAccessor(), targetedFields, resolver, resourceGraph,
            resourceFactory, [], loggerFactory, definitionAccessor, new TestCurrentUserContext(auth0Id));
        UserRepository repository = new(targetedFields, resolver, resourceGraph, resourceFactory, [], loggerFactory,
            currentUserRepository, definitionAccessor, null!); //only project-list filters use the membership repository
        return (repository, resourceGraph.GetResourceType<User>());
    }

    private sealed class TestCurrentUserContext(string auth0Id) : ICurrentUserContext
    {
        public string Auth0Id => auth0Id;
        public string Email => "same@example.com";
        public string GivenName => "Test";
        public string FamilyName => "User";
        public string Name => "Test User";
        public string Avatar => string.Empty;
        public bool EmailVerified => true;
        public UserSecret? ParatextLogin(string connection, int userId) => null;
        public UserSecret? ParatextToken(UserIdentitySchema ptIdentity, int userId) => null;
        public UserSecret? ParatextToken(JToken ptIdentity, int id) => null;
    }
}
