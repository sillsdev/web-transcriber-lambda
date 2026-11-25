using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Middleware;
using JsonApiDotNetCore.Resources;
using JsonApiDotNetCore.Resources.Annotations;
using JsonApiDotNetCore.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using SIL.Paratext.Models;
using SIL.Transcriber;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Services;
using SIL.Transcriber.Services.Contracts;
using System.Net;
using Xunit;

namespace TranscriberAPI.Tests.Services;

// POST /api/mediafiles must be idempotent on OfflineId so the web client's
// Upload Pending drain can safely retry a POST whose response was lost.
// The matching rule mirrors OfflineDataService's ITF import
// (OfflineId equal and the existing row not archived).
public class MediafileServiceTests
{
    private const int PlanId = 501;
    private const string OfflineId = "pending-blob-key-1";

    [Fact]
    public async Task CreateAsync_WithOfflineIdOfExistingRow_ReturnsExistingRowWithoutInserting()
    {
        await using ServiceProvider provider = BuildServiceProvider();
        int existingId = await SeedAsync(provider, NewAudioMediafile(OfflineId, archived: false));

        Mediafile? result = await CreateViaServiceAsync(provider, NewAudioMediafile(OfflineId, archived: false));

        Assert.NotNull(result);
        Assert.Equal(existingId, result.Id);
        // The client retries because it never got (or used) the signed PUT url; give it a fresh one.
        Assert.Equal("PUT:existing.webm", result.AudioUrl);
        Assert.Equal(1, await CountAsync(provider, m => m.OfflineId == OfflineId));
    }

    [Fact]
    public async Task CreateAsync_WithoutOfflineId_InsertsNewRow()
    {
        await using ServiceProvider provider = BuildServiceProvider();
        int existingId = await SeedAsync(provider, NewAudioMediafile(null, archived: false));

        Mediafile? result = await CreateViaServiceAsync(provider, NewTextMediafile(null));

        Assert.NotNull(result);
        Assert.NotEqual(existingId, result.Id);
        Assert.Equal(2, await CountAsync(provider, _ => true));
    }

    [Fact]
    public async Task CreateAsync_WithOfflineIdOfArchivedRowOnly_InsertsNewRow()
    {
        await using ServiceProvider provider = BuildServiceProvider();
        int archivedId = await SeedAsync(provider, NewAudioMediafile(OfflineId, archived: true));

        Mediafile? result = await CreateViaServiceAsync(provider, NewTextMediafile(OfflineId));

        Assert.NotNull(result);
        Assert.NotEqual(archivedId, result.Id);
        Assert.Equal(2, await CountAsync(provider, m => m.OfflineId == OfflineId));
    }

    [Fact]
    public async Task CreateAsync_WithDifferentOfflineId_InsertsNewRow()
    {
        await using ServiceProvider provider = BuildServiceProvider();
        int existingId = await SeedAsync(provider, NewAudioMediafile(OfflineId, archived: false));

        Mediafile? result = await CreateViaServiceAsync(provider, NewTextMediafile("another-blob-key"));

        Assert.NotNull(result);
        Assert.NotEqual(existingId, result.Id);
        Assert.Equal(2, await CountAsync(provider, _ => true));
    }

    private static Mediafile NewAudioMediafile(string? offlineId, bool archived) => new()
    {
        PlanId = PlanId,
        OfflineId = offlineId,
        Archived = archived,
        ContentType = "audio/webm",
        OriginalFile = "existing.webm",
        S3File = "existing.webm",
        S3Folder = "folder/",
        VersionNumber = 1,
    };

    // text/* skips the S3 file-name and signed-url logic, so only the dedupe/insert path is exercised.
    private static Mediafile NewTextMediafile(string? offlineId) => new()
    {
        PlanId = PlanId,
        OfflineId = offlineId,
        ContentType = "text/markdown",
        OriginalFile = "note.md",
        Transcription = "note",
        VersionNumber = 1,
    };

    private static async Task<int> SeedAsync(ServiceProvider provider, Mediafile mediafile)
    {
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        AppDbContext dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        dbContext.Users.Add(new User
        {
            Id = 1,
            Name = "Test User",
            Email = "test@example.com",
            ExternalId = FakeCurrentUserContext.TestAuth0Id
        });
        // Mediafile.PlanId is required, so JADNC's read-back after insert inner-joins Plan.
        dbContext.Plans.Add(new Plan { Id = PlanId, Name = "Plan", Slug = "plan", ProjectId = 1, OwnerId = 1, PlantypeId = 1 });
        bool archive = mediafile.Archived;
        dbContext.Mediafiles.Add(mediafile);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        if (archive)
        {
            // AppDbContext forces Archived=false on insert; a delete is turned into a soft delete (Archived=true).
            dbContext.Mediafiles.Remove(mediafile);
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
            Assert.True(dbContext.Mediafiles.Single(m => m.Id == mediafile.Id).Archived);
        }
        return mediafile.Id;
    }

    private static async Task<int> CountAsync(ServiceProvider provider, System.Linq.Expressions.Expression<Func<Mediafile, bool>> predicate)
    {
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        AppDbContext dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await dbContext.Mediafiles.CountAsync(predicate, TestContext.Current.CancellationToken);
    }

    // Simulates what the JSON:API middleware sets up for POST /api/mediafiles, then calls the service.
    private static async Task<Mediafile?> CreateViaServiceAsync(ServiceProvider provider, Mediafile resource)
    {
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        IServiceProvider sp = scope.ServiceProvider;
        ResourceType mediafileType = sp.GetRequiredService<IResourceGraph>().GetResourceType<Mediafile>();

        JsonApiRequest request = (JsonApiRequest)sp.GetRequiredService<IJsonApiRequest>();
        request.Kind = EndpointKind.Primary;
        request.PrimaryResourceType = mediafileType;
        request.WriteOperation = WriteOperationKind.CreateResource;

        TargetedFields targeted = (TargetedFields)sp.GetRequiredService<ITargetedFields>();
        foreach (string name in new[] { "plan-id", "offline-id", "content-type", "original-file", "transcription", "version-number" })
        {
            AttrAttribute attr = mediafileType.GetAttributeByPublicName(name);
            targeted.Attributes.Add(attr);
        }

        MediafileService service = (MediafileService)sp.GetRequiredService<IResourceService<Mediafile, int>>();
        return await service.CreateAsync(resource, TestContext.Current.CancellationToken);
    }

    private static ServiceProvider BuildServiceProvider()
    {
        // MediafileService depends on AeroService, whose constructor requires these; values are unused here.
        foreach (string name in new[] { "SIL_TR_AERO_DOMAIN", "SIL_TR_AERO_BUCKET" })
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                Environment.SetEnvironmentVariable(name, "test");
        }
        string databaseName = $"mediafile-service-{Guid.NewGuid():N}";
        ServiceCollection services = new();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddSingleton<ICurrentUserContext, FakeCurrentUserContext>();
        services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddScoped<AppDbContextResolver>();
        services.AddJsonApi<AppDbContext>(
            options => {
                options.Namespace = "api";
                options.AllowUnknownQueryStringParameters = true;
                options.AllowUnknownFieldsInRequestBody = true;
            },
            discovery => discovery.AddAssembly(typeof(Project).Assembly));
        services.RegisterRepositories();
        services.RegisterServices();
        services.AddSingleton<IS3Service, FakeS3Service>();
        services.AddSingleton<ISQSService, FakeSqsService>();
        return services.BuildServiceProvider();
    }

    private sealed class FakeCurrentUserContext : ICurrentUserContext
    {
        public const string TestAuth0Id = "auth0|mediafile-service-tests";

        public string Auth0Id => TestAuth0Id;
        public string Email => "test@example.com";
        public string GivenName => "Test";
        public string FamilyName => "User";
        public string Name => "Test User";
        public string Avatar => string.Empty;
        public bool EmailVerified => true;
        public UserSecret? ParatextLogin(string connection, int userId) => null;
        public UserSecret? ParatextToken(Auth0.ManagementApi.UserIdentitySchema ptIdentity, int userId) => null;
        public UserSecret? ParatextToken(JToken ptIdentity, int id) => null;
    }

    private sealed class FakeSqsService : ISQSService
    {
        public Task<int> MessageCount(string queue) => Task.FromResult(0);
        public Task<int> BBMessageCount() => Task.FromResult(0);
        public string SendBBResourceMessage(string filesetId, string book, int chapter, int? psgId, int sectionId, int planId, string lang, string desc, int startverse, int endverse, int seq, int artifactTypeId, int? artifactCategoryId, int orgWorkflowStepId, string token) => string.Empty;
        public string SendBBGeneralMessage(string filesetId, string? codec, string book, int chapter, int planId, string lang, string desc, int artifactTypeId, int? artifactCategoryId, string token) => string.Empty;
        public string SendExportMessage(int projectId, string folder, string ptfFile, int start) => string.Empty;
        public string SendMessage(string url, string body, string? deDup, string? groupId) => string.Empty;
    }

    private sealed class FakeS3Service : IS3Service
    {
        public Task<S3Response> CreateBucketAsync(string bucketName) => Task.FromResult(new S3Response { Status = HttpStatusCode.OK });
        public Task<S3Response> UploadFileAsync(Stream stream, bool overwriteifExists, string fileName, string folder = "", string bucket = "") => Task.FromResult(new S3Response { Status = HttpStatusCode.OK, Message = fileName });
        public Task<S3Response> CopyFile(string fileName, string newFileName, string folder = "", string newFolder = "") => Task.FromResult(new S3Response { Status = HttpStatusCode.OK, Message = newFileName });
        public Task<HttpStatusCode> CopyS3FileAsync(string sourceFileUrl, string destinationBucket, string folder, string filename) => Task.FromResult(HttpStatusCode.OK);
        public Task<HttpStatusCode> CopyS3FileAsync(string sourceFileUrl, string folder, string filename) => Task.FromResult(HttpStatusCode.OK);
        public Task<S3Response> RenameFile(string fileName, string newFileName, string folder = "") => Task.FromResult(new S3Response { Status = HttpStatusCode.OK, Message = newFileName });
        public Task<S3Response> RemoveFile(string fileName, string folder = "", string bucket = "") => Task.FromResult(new S3Response { Status = HttpStatusCode.OK });
        public Task<S3Response> ListObjectsAsync(string folder = "") => Task.FromResult(new S3Response { Status = HttpStatusCode.OK });
        public Task<S3Response> ReadObjectDataAsync(string keyName, string folder = "", bool forWrite = false) => Task.FromResult(new S3Response { Status = HttpStatusCode.OK });
        public Task<bool> FileExistsAsync(string fileName, string folder = "", string bucket = "") => Task.FromResult(false);
        public S3Response SignedUrlForGet(string fileName, string folder, string contentType) => new() { Status = HttpStatusCode.OK, Message = $"GET:{fileName}" };
        public S3Response SignedUrlForPut(string fileName, string folder, string contentType, string bucket = "", string accesskey = "", string secret = "") => new() { Status = HttpStatusCode.OK, Message = $"PUT:{fileName}" };
        public Task<string> GetFilename(string folder, string filename, bool overwrite = false, string suffix = "") => Task.FromResult(filename);
        public Task<S3Response> MakePublic(string fileName, string folder = "", string bucket = "") => Task.FromResult(new S3Response { Status = HttpStatusCode.OK });
        public Task<S3Response> BucketOwner(string fileName, string folder = "", string bucket = "") => Task.FromResult(new S3Response { Status = HttpStatusCode.OK });
        public string GetPublicUrl(string fileName, string folder = "", string bucket = "") => fileName;
        public Task<MultipartInitiateResponse> InitiateMultipartUploadAsync(string key, string contentType, int parts, string folder, bool aerobucket) => Task.FromResult(new MultipartInitiateResponse());
        public Task<Fileresponse> CompleteMultipartUploadAsync(string key, string uploadId, List<MultipartPartETag> parts) => Task.FromResult(new Fileresponse { Status = HttpStatusCode.OK });
        public Task<Fileresponse> AbortMultipartUploadAsync(string key, string uploadId) => Task.FromResult(new Fileresponse { Status = HttpStatusCode.OK });
        public Task<Fileresponse> ReplaceMultipartPartAsync(string uploadId, int part, string key, string folder = "") => Task.FromResult(new Fileresponse { Status = HttpStatusCode.OK });
    }
}
