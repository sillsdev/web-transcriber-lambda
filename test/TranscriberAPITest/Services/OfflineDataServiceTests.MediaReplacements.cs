using Microsoft.Extensions.DependencyInjection;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Repositories;
using SIL.Transcriber.Services;
using SIL.Transcriber.Services.Contracts;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using Xunit;

namespace TranscriberAPI.Tests.Services;

// media replacements travel with a project: exports, copies, imports, data changes and project data
public partial class OfflineDataServiceTests
{
    // on top of the export fixture (project 2201, passage 2501):
    // a live replacement, an archived one, and one in another project of the same organization
    private const int LiveReplacementId = 2871;
    private const int ArchivedReplacementId = 2872;
    private const int OtherProjectReplacementId = 2873;

    private static int SeedReplacementFixture(AppDbContext dbContext)
    {
        ExportFixture fixture = SeedExportCategoryFixture(dbContext);
        dbContext.Projects.Add(new Project { Id = 2202, Name = "Other Project", OrganizationId = 2001, GroupId = 2101, OwnerId = 1, ProjecttypeId = 1 });
        dbContext.Plans.Add(new Plan { Id = 2302, Name = "Other Plan", ProjectId = 2202, PlantypeId = 1, OwnerId = 1 });
        dbContext.Sections.Add(new Section { Id = 2402, Name = "Other Section", PlanId = 2302, Sequencenum = 1, Level = 1, PublishTo = "{}" });
        dbContext.Passages.Add(new Passage { Id = 2502, Title = "Other Passage", Book = "GEN", Reference = "1:2", Sequencenum = 1, SectionId = 2402, PassagetypeId = 1 });
        dbContext.Mediafiles.AddRange(
            new Mediafile { Id = 2851, PlanId = 2301, PassageId = 2501, S3File = "replacement.wav", ContentType = "audio/wav" },
            new Mediafile { Id = 2852, PlanId = 2301, PassageId = 2501, S3File = "output.wav", ContentType = "audio/wav" },
            new Mediafile { Id = 2853, PlanId = 2302, PassageId = 2502, S3File = "other.wav", ContentType = "audio/wav" });
        dbContext.Mediareplacements.AddRange(
            Replacement(LiveReplacementId, 2501, 2851, 2852),
            Replacement(ArchivedReplacementId, 2501, 2851, null),
            Replacement(OtherProjectReplacementId, 2502, 2853, null));
        dbContext.Organizationschemes.Add(new Organizationscheme { Id = 2881, Name = "Export Scheme", OrganizationId = 2001 });
        dbContext.Organizationschemesteps.Add(new Organizationschemestep { Id = 2882, OrganizationschemeId = 2881 });
        return fixture.ProjectId;
    }

    private static Mediareplacement Replacement(int id, int passageId, int replacementId, int? outputId) => new()
    {
        Id = id,
        Passage = null!,
        PassageId = passageId,
        ReplacementMediafile = null!,
        ReplacementMediafileId = replacementId,
        OutputMediafileId = outputId,
        SelectionStart = 1.25,
        SelectionEnd = 2.5,
    };

    // adding forces Archived off, so archive the way a delete does
    private static async Task ArchiveReplacement(ServiceProvider provider, int id)
    {
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        AppDbContext dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        dbContext.Mediareplacements.Remove(dbContext.Mediareplacements.Single(m => m.Id == id));
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<(ServiceProvider provider, int projectId)> ReplacementProvider(string name)
    {
        ServiceProvider provider = BuildServiceProvider($"{name}-{Guid.NewGuid():N}");
        int projectId;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            projectId = SeedReplacementFixture(dbContext);
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await ArchiveReplacement(provider, ArchivedReplacementId);
        return (provider, projectId);
    }

    [Fact]
    public async Task ExportProjectPTF_IncludesOnlyTheProjectsLiveMediaReplacements()
    {
        (ServiceProvider provider, int projectId) = await ReplacementProvider("offline-export-replacements");
        await using ServiceProvider _ = provider;

        byte[] archiveBytes;
        await using (AsyncServiceScope exportScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)exportScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            FakeS3Service s3Service = (FakeS3Service)exportScope.ServiceProvider.GetRequiredService<IS3Service>();
            Fileresponse response = service.ExportProjectPTF(projectId, 0);
            Assert.Equal(HttpStatusCode.PartialContent, response.Status);
            archiveBytes = s3Service.GetFileBytes("exports", response.Message);
        }

        using ZipArchive archive = OpenArchive(archiveBytes);
        Assert.NotNull(archive.GetEntry("data/I_mediareplacements.json"));
        Assert.Equal([LiveReplacementId.ToString()], GetEntryIds(archiveBytes, "I_mediareplacements.json"));
        // the steps after the new one still run - each export step has its own number
        Assert.Equal(["2881"], GetEntryIds(archiveBytes, "organizationschemes.json"));
        Assert.Equal(["2882"], GetEntryIds(archiveBytes, "organizationschemesteps.json"));
    }

    [Fact]
    public async Task ImportCopyProjectAsync_CopiesMediaReplacementsOntoTheCopiedPassageAndRecordings()
    {
        await using ServiceProvider provider = BuildServiceProvider($"offline-copy-replacements-{Guid.NewGuid():N}");
        CopyProjectResourceFixture fixture;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            FakeS3Service s3Service = (FakeS3Service)setupScope.ServiceProvider.GetRequiredService<IS3Service>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            fixture = SeedCopyProjectResourceFixture(dbContext, s3Service);
            dbContext.Mediafiles.AddRange(
                new Mediafile { Id = 3621, PlanId = 3202, PassageId = 3204, ContentType = "audio/wav", OriginalFile = "replacement.wav", S3File = "replacement.wav" },
                new Mediafile { Id = 3622, PlanId = 3202, PassageId = 3204, ContentType = "audio/wav", OriginalFile = "output.wav", S3File = "output.wav" });
            dbContext.Mediareplacements.AddRange(
                Replacement(3631, 3204, 3621, 3622),
                Replacement(3632, 3204, 3621, null));
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
            foreach (string f in new[] { "replacement.wav", "output.wav" })
                SeedS3File(s3Service, "copy-resource-organization/copy-resource-source-plan", f, f);
        }
        await ArchiveReplacement(provider, 3632);

        await using (AsyncServiceScope copyScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)copyScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            Fileresponse response = await service.ImportCopyProjectAsync(fixture.OrganizationId, fixture.SourceProjectId, 0, "");
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using AsyncServiceScope assertScope = provider.CreateAsyncScope();
        AppDbContext db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Plan copiedPlan = db.PlansData.Single(p => p.Project.OrganizationId == fixture.OrganizationId && p.Id != 3202);
        Passage copiedPassage = db.PassagesData.Single(p => p.Section != null && p.Section.PlanId == copiedPlan.Id && p.Title == "Primary Passage");
        Mediafile copiedReplacement = db.Mediafiles.Single(m => m.PlanId == copiedPlan.Id && m.OriginalFile == "replacement.wav");
        Mediafile copiedOutput = db.Mediafiles.Single(m => m.PlanId == copiedPlan.Id && m.OriginalFile == "output.wav");

        Mediareplacement copy = Assert.Single(db.Mediareplacements.Where(m => m.Id != 3631 && m.Id != 3632));
        Assert.Equal(copiedPassage.Id, copy.PassageId);
        Assert.Equal(copiedReplacement.Id, copy.ReplacementMediafileId);
        Assert.Equal(copiedOutput.Id, copy.OutputMediafileId);
        Assert.Equal("3631", copy.OfflineId);
        Assert.Equal(1.25, copy.SelectionStart);
        Assert.Equal(2.5, copy.SelectionEnd);
        Assert.False(copy.Archived);
    }

    [Fact]
    public async Task ProcessImportCopyFileAsync_ImportsMediaReplacementsThroughTheImportMap()
    {
        // The destination already has an unrelated passage, recording and replacement with the archive's ids -
        // none may be reused or linked. 9872 belongs to a passage that isn't in the archive's project.
        await using ServiceProvider provider = BuildServiceProvider($"offline-import-replacements-{Guid.NewGuid():N}");
        int targetOrgId;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            targetOrgId = SeedTargetOrganization(dbContext, "Import Target Replacements");
            dbContext.Passages.Add(new Passage { Id = int.Parse(SourcePrimaryPassageId), Title = "Unrelated Passage", SectionId = 999999, PassagetypeId = 1 });
            dbContext.Mediafiles.Add(new Mediafile { Id = 9861, PlanId = 999999, ContentType = "audio/wav", OriginalFile = "unrelated.wav" });
            dbContext.Mediareplacements.Add(Replacement(9871, int.Parse(SourcePrimaryPassageId), 9861, null));
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        byte[] archiveBytes;
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
            archiveBytes = CreateArchiveWithMedia(archiveScope.ServiceProvider,
                (plan, passage) => [
                    new() { Id = 9861, Plan = plan, PlanId = plan.Id, Passage = passage, PassageId = passage.Id, ContentType = "audio/wav", OriginalFile = "replacement.wav", S3File = "replacement.wav" },
                    new() { Id = 9862, Plan = plan, PlanId = plan.Id, Passage = passage, PassageId = passage.Id, ContentType = "audio/wav", OriginalFile = "output.wav", S3File = "output.wav" },
                ],
                (passage, media) => [
                    new() { Id = 9871, Passage = passage, PassageId = passage.Id, ReplacementMediafile = media[0], ReplacementMediafileId = media[0].Id,
                        OutputMediafile = media[1], OutputMediafileId = media[1].Id, SelectionStart = 1.25, SelectionEnd = 2.5 },
                    new() { Id = 9872, Passage = new Passage { Id = 9899, Title = "Elsewhere" }, PassageId = 9899,
                        ReplacementMediafile = media[0], ReplacementMediafileId = media[0].Id },
                ],
                ("replacement.wav", "replacement"), ("output.wav", "output"));

        await using (AsyncServiceScope importScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)importScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            using ZipArchive archive = OpenArchive(archiveBytes);
            Fileresponse response = await service.ProcessImportCopyFileAsync(archive, targetOrgId, "replacements.ptf", 0, "media-replacements");
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using AsyncServiceScope assertScope = provider.CreateAsyncScope();
        AppDbContext db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Plan imported = db.PlansData.Single(p => p.Project.OrganizationId == targetOrgId);
        Passage importedPassage = db.PassagesData.Single(p => p.Section != null &&p.Section.PlanId == imported.Id);
        Mediafile replacement = db.Mediafiles.Single(m => m.PlanId == imported.Id && m.OriginalFile == "replacement.wav");
        Mediafile output = db.Mediafiles.Single(m => m.PlanId == imported.Id && m.OriginalFile == "output.wav");

        Mediareplacement copy = Assert.Single(db.Mediareplacements.Where(m => m.OfflineId == "9871"));
        Assert.NotEqual(9871, copy.Id);
        Assert.Equal(importedPassage.Id, copy.PassageId);
        Assert.Equal(replacement.Id, copy.ReplacementMediafileId);
        Assert.Equal(output.Id, copy.OutputMediafileId);
        Assert.Equal(1.25, copy.SelectionStart);
        Assert.Equal(2.5, copy.SelectionEnd);
        Assert.DoesNotContain(db.Mediareplacements, m => m.OfflineId == "9872");

        Mediareplacement local = db.Mediareplacements.Single(m => m.Id == 9871);
        Assert.Equal(int.Parse(SourcePrimaryPassageId), local.PassageId);
        Assert.Equal(9861, local.ReplacementMediafileId);
    }

    [Theory]
    [InlineData("10", false)]
    [InlineData("11", true)]
    public async Task GetProjectChanges_ReportsMediaReplacementsFromVersion11(string version, bool expected)
    {
        (ServiceProvider provider, int projectId) = await ReplacementProvider("datachanges-replacements");
        await using ServiceProvider _ = provider;
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        DataChangeService service = scope.ServiceProvider.GetRequiredService<DataChangeService>();

        Datachanges result = service.GetProjectChanges("another-client",
            [new ProjDate { id = projectId, since = DateTime.UtcNow.AddMinutes(-5) }], version);

        Assert.Equal(-1, result.Startnext);
        List<int> changed = [.. result.Changes.Where(c => c.Type == Tables.ToType(Tables.Mediareplacements)).SelectMany(c => c.Ids)];
        List<int> deleted = [.. result.Deleted.Where(c => c.Type == Tables.ToType(Tables.Mediareplacements)).SelectMany(c => c.Ids)];
        if (expected)
        {
            Assert.Equal([LiveReplacementId], changed);
            Assert.Equal([ArchivedReplacementId], deleted);
        }
        else
        {
            Assert.Empty(changed);
            Assert.Empty(deleted);
        }
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(11, true)]
    public async Task ProjData_IncludesLiveMediaReplacementsFromVersion11(int version, bool expected)
    {
        (ServiceProvider provider, int projectId) = await ReplacementProvider("projdata-replacements");
        await using ServiceProvider _ = provider;
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        ProjDataRepository repository = scope.ServiceProvider.GetRequiredService<ProjDataRepository>();

        IQueryable<Projdata> result = (IQueryable<Projdata>)typeof(ProjDataRepository)
            .GetMethod("FromStartIndex", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(repository, [null, "0", $"{{\"version\":{version}}}", projectId.ToString()])!;
        Projdata data = result.First();

        Assert.Equal(-1, data.StartNext);
        Assert.Equal(expected, data.Json!.Contains($"\"{LiveReplacementId}\""));
        Assert.DoesNotContain($"\"{ArchivedReplacementId}\"", data.Json);
        Assert.DoesNotContain($"\"{OtherProjectReplacementId}\"", data.Json);
    }

    private static MediafileService GetMediafileService(IServiceProvider services)
    {
        foreach (string name in new[] { "SIL_TR_AERO_DOMAIN", "SIL_TR_AERO_BUCKET" }) //AeroService ctor needs these
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                Environment.SetEnvironmentVariable(name, "test");
        return services.GetRequiredService<MediafileService>();
    }

    private static async Task<ServiceProvider> SignedUrlProvider(string name, params Mediafile[] media)
    {
        ServiceProvider provider = BuildServiceProvider($"{name}-{Guid.NewGuid():N}");
        await using AsyncServiceScope setupScope = provider.CreateAsyncScope();
        AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        SeedLookupData(dbContext);
        SeedCurrentUser(dbContext);
        dbContext.Organizations.Add(new Organization { Id = 4101, Name = "Fix Org", Slug = "fix-org", OwnerId = 1 });
        dbContext.Projects.Add(new Project { Id = 4102, Name = "Fix Project", OrganizationId = 4101, OwnerId = 1, ProjecttypeId = 1 });
        dbContext.Plans.Add(new Plan { Id = 4103, Name = "Fix Plan", Slug = "fix-plan", ProjectId = 4102, OwnerId = 1, PlantypeId = 1 });
        dbContext.Mediafiles.AddRange(media);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        return provider;
    }

    [Fact]
    public async Task SignedUrls_UseTheRecordingsOwnFolderOrItsPlansFolder()
    {
        await using ServiceProvider provider = await SignedUrlProvider("signed-urls");
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        MediafileService service = GetMediafileService(scope.ServiceProvider);
        FakeS3Service s3 = (FakeS3Service)scope.ServiceProvider.GetRequiredService<IS3Service>();

        Assert.Equal("a.wav", service.GetSignedGetUrl(new Mediafile { PlanId = 4103, S3File = "a.wav" }));
        Assert.Equal("b.wav", service.GetSignedGetUrl(new Mediafile { PlanId = 4103, S3File = "b.wav", S3Folder = "custom/folder/" }));
        Assert.Equal("c.wav", service.GetSignedPutUrl(new Mediafile { PlanId = 4103, S3File = "c.wav" }));
        Assert.Null(service.GetSignedGetUrl(new Mediafile { PlanId = 4103 }));
        Assert.Null(service.GetSignedPutUrl(new Mediafile { PlanId = 4103 }));

        Assert.Equal([("a.wav", "fix-org/fix-plan"), ("b.wav", "custom/folder")], s3.SignedGets);
        Assert.Equal([("c.wav", "fix-org/fix-plan")], s3.SignedPuts);
    }

    [Fact]
    public async Task GetFixDuration_SignsOnlyLiveAudioWithoutADuration()
    {
        await using ServiceProvider provider = await SignedUrlProvider("fix-duration",
            new Mediafile { Id = 4112, PlanId = 4103, ContentType = "audio/mpeg", Duration = 0, S3File = "zero.mp3", S3Folder = "custom/folder" },
            new Mediafile { Id = 4111, PlanId = 4103, ContentType = "audio/wav", S3File = "missing.wav" },
            new Mediafile { Id = 4113, PlanId = 4103, ContentType = "audio/wav", Duration = 12, S3File = "timed.wav" },
            new Mediafile { Id = 4114, PlanId = 4103, ContentType = "text/markdown", S3File = "note.md" },
            new Mediafile { Id = 4115, PlanId = 4103, ContentType = "audio/wav", S3File = "deleted.wav" });
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = archiveScope.ServiceProvider.GetRequiredService<AppDbContext>();
            dbContext.Mediafiles.Remove(dbContext.Mediafiles.Single(m => m.Id == 4115));
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        MediafileService service = GetMediafileService(scope.ServiceProvider);
        FakeS3Service s3 = (FakeS3Service)scope.ServiceProvider.GetRequiredService<IS3Service>();

        List<SimpleResponse> bad = [.. service.GetFixDuration()];

        Assert.Equal([4111, 4112], bad.Select(r => r.Id));
        Assert.Equal(["missing.wav", "zero.mp3"], bad.Select(r => r.Message));
        Assert.Equal([("missing.wav", "fix-org/fix-plan"), ("zero.mp3", "custom/folder")], s3.SignedGets);
    }
}
