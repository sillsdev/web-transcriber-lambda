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
    [Fact]
    public async Task Auth0IdFilter_ForMergedDuplicate_ReturnsOldestUser()
    {
        const string dupAuth0Id = "oauth2|Paratext-Transcriber|dup";
        using AppDbContext dbContext = CreateDbContext(dupAuth0Id);
        dbContext.Users.AddRange(
            new User { Id = 1, Email = "same@example.com", ExternalId = "google-oauth2|oldest" },
            new User { Id = 2, Email = "same@example.com", ExternalId = dupAuth0Id });
        dbContext.Organizations.Add(new Organization { Id = 10, Name = "Team" });
        //the duplicate's copy of a membership the oldest user already had is archived by the merge
        dbContext.Organizationmemberships.AddRange(
            new Organizationmembership { Id = 100, UserId = 1, OrganizationId = 10 },
            new Organizationmembership { Id = 101, UserId = 2, OrganizationId = 10, Archived = true });
        dbContext.SaveChanges();
        (UserRepository repository, ResourceType userType) = CreateRepository(dbContext, dupAuth0Id);

        IReadOnlyCollection<User> users = await repository.GetAsync(new QueryLayer(userType)
        {
            Filter = new ComparisonExpression(
                ComparisonOperator.Equals,
                new ResourceFieldChainExpression(userType.GetAttributeByPublicName("auth0-id")),
                new LiteralConstantExpression(dupAuth0Id))
        }, CancellationToken.None);

        Assert.Equal(1, Assert.Single(users).Id);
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
