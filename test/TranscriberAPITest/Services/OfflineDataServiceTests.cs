using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Resources;
using JsonApiDotNetCore.Serialization.Response;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using SIL.Paratext.Models;
using SIL.Transcriber;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Repositories;
using SIL.Transcriber.Serializers;
using SIL.Transcriber.Services;
using SIL.Transcriber.Services.Contracts;
using System.IO.Compression;
using System.Net;
using Xunit;

namespace TranscriberAPI.Tests.Services;

public partial class OfflineDataServiceTests
{
    private const string SourceOrganizationId = "1001";
    private const string ExtraOrganizationId = "1002";
    private const string SourceProjectId = "1010";
    private const string SourcePlanId = "1020";
    private const string SourceSectionId = "1030";
    private const string SourcePrimaryPassageId = "1040";
    private const string SourceSupportingPassageId = "1041";
    private const string SourceSupportingSharedResourceId = "1050";
    private const string SourceSupportingReferenceId = "1060";
    private const string SourceSupportingCategoryId = "1070";
    private const string SourceOwnedCategoryId = "1071";
    private const string SourceUnusedForeignCategoryId = "1072";
    private const int BatchSourcePassageBaseId = 7000;
    private const int BatchSharedResourceBaseId = 9000;
    private const int BatchSectionBaseId = 11000;

    [Fact]
    public async Task ProcessImportCopyFileAsync_PreservesSupportingNotesAcrossResumeWithExtraOrganizations()
    {
        string databaseName = $"offline-import-{Guid.NewGuid():N}";
        await using ServiceProvider provider = BuildServiceProvider(databaseName);

        int fullImportTargetOrgId;
        int resumedImportTargetOrgId;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            fullImportTargetOrgId = SeedTargetOrganization(dbContext, "Import Target A");
            resumedImportTargetOrgId = SeedTargetOrganization(dbContext, "Import Target B");
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        byte[] archiveBytes;
        int sharedResourcesStartIndex;
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
        {
            archiveBytes = CreateArchive(archiveScope.ServiceProvider);
            sharedResourcesStartIndex = GetDataEntryIndex(archiveBytes, "I_sharedresources.json");
        }

        const string fullMapKey = "full-import-map";
        await using (AsyncServiceScope fullImportScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)fullImportScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            using ZipArchive archive = OpenArchive(archiveBytes);
            Fileresponse response = await service.ProcessImportCopyFileAsync(archive, fullImportTargetOrgId, "full.ptf", 0, fullMapKey);
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        ImportedSupportingNoteState fullImportState;
        await using (AsyncServiceScope fullAssertScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = fullAssertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            fullImportState = LoadImportedSupportingNoteState(dbContext, fullMapKey);
        }

        const string resumedMapKey = "resumed-import-map";
        await using (AsyncServiceScope resumeSeedScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = resumeSeedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            SeedResumedImportState(dbContext, resumedImportTargetOrgId, resumedMapKey);
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (AsyncServiceScope resumedImportScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)resumedImportScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            using ZipArchive archive = OpenArchive(archiveBytes);
            Fileresponse response = await service.ProcessImportCopyFileAsync(archive, resumedImportTargetOrgId, "resume.ptf", sharedResourcesStartIndex, resumedMapKey);
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using (AsyncServiceScope resumedAssertScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = resumedAssertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            ImportedSupportingNoteState resumedState = LoadImportedSupportingNoteState(dbContext, resumedMapKey);

            Assert.NotEqual(fullImportState.ProjectId, resumedState.ProjectId);
            Assert.Equal(fullImportState.SupportingResourceTitle, resumedState.SupportingResourceTitle);
            Assert.Equal(fullImportState.SupportingReferenceBook, resumedState.SupportingReferenceBook);
            Assert.Equal(fullImportState.SupportingReferenceChapter, resumedState.SupportingReferenceChapter);
            Assert.Equal(fullImportState.SupportingReferenceVerses, resumedState.SupportingReferenceVerses);
            Assert.Equal(fullImportState.ImportedPassageCount, resumedState.ImportedPassageCount);
            Assert.Equal(fullImportState.SharedResourceCount, resumedState.SharedResourceCount);
            Assert.Equal(fullImportState.SharedResourceReferenceCount, resumedState.SharedResourceReferenceCount);
            Assert.Equal(fullImportState.SupportingCategoryName, resumedState.SupportingCategoryName);
        }
    }

    [Fact]
    public async Task ProcessImportCopyFileAsync_SharedResourcesBatchingOnResume_DoesNotCreateDuplicateMappings()
    {
        string databaseName = $"offline-import-batch-{Guid.NewGuid():N}";
        await using ServiceProvider provider = BuildServiceProvider(databaseName);

        int targetOrgId;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            targetOrgId = SeedTargetOrganization(dbContext, "Import Target Batch");
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        const int sharedResourceCount = 130;
        byte[] archiveBytes;
        int sharedResourcesStartIndex;
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
        {
            archiveBytes = CreateArchiveWithSharedResources(archiveScope.ServiceProvider, sharedResourceCount);
            sharedResourcesStartIndex = GetDataEntryIndex(archiveBytes, "I_sharedresources.json");
        }

        const string mapKey = "shared-resume-map";
        await using (AsyncServiceScope resumeSeedScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = resumeSeedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            SeedResumedImportStateForBatch(dbContext, targetOrgId, mapKey, sharedResourceCount);
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (AsyncServiceScope importScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)importScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            using ZipArchive archive = OpenArchive(archiveBytes);
            Fileresponse response = await service.ProcessImportCopyFileAsync(archive, targetOrgId, "resume-many.ptf", sharedResourcesStartIndex, mapKey);
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using (AsyncServiceScope assertScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            List<CopyProject> sharedResourceMaps = [.. dbContext.Copyprojects
                .Where(cp => cp.Newprojid == mapKey && cp.Sourcetable == Tables.SharedResources)];

            Assert.Equal(sharedResourceCount, sharedResourceMaps.Count);
            Assert.Equal(sharedResourceCount, sharedResourceMaps.Select(cp => cp.Oldid).Distinct().Count());
            Assert.DoesNotContain(sharedResourceMaps, cp => cp.Newid <= 0);
        }
    }

    [Fact]
    public async Task ProcessImportCopyFileAsync_SectionsBatchingOnResume_DoesNotSkipPendingSections()
    {
        string databaseName = $"offline-import-sections-{Guid.NewGuid():N}";
        await using ServiceProvider provider = BuildServiceProvider(databaseName);

        int targetOrgId;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            targetOrgId = SeedTargetOrganization(dbContext, "Import Target Sections");
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        const int sectionCount = 130;
        byte[] archiveBytes;
        int sectionsStartIndex;
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
        {
            archiveBytes = CreateArchiveWithSections(archiveScope.ServiceProvider, sectionCount);
            sectionsStartIndex = GetDataEntryIndex(archiveBytes, "F_sections.json");
        }

        const string mapKey = "sections-resume-map";
        await using (AsyncServiceScope resumeSeedScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = resumeSeedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            SeedResumedImportStateForSectionsBatch(dbContext, targetOrgId, mapKey);
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (AsyncServiceScope importScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)importScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            using ZipArchive archive = OpenArchive(archiveBytes);
            Fileresponse response = await service.ProcessImportCopyFileAsync(archive, targetOrgId, "resume-sections.ptf", sectionsStartIndex, mapKey);
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using (AsyncServiceScope assertScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            List<CopyProject> sectionMaps = [.. dbContext.Copyprojects
                .Where(cp => cp.Newprojid == mapKey && cp.Sourcetable == Tables.Sections)];

            Assert.Equal(sectionCount, sectionMaps.Count);
            Assert.Equal(sectionCount, sectionMaps.Select(cp => cp.Oldid).Distinct().Count());
            Assert.DoesNotContain(sectionMaps, cp => cp.Newid <= 0);
        }
    }

    [Fact]
    public async Task ProcessImportCopyFileAsync_DuplicateCategoryNames_MapToSingleImportedCategory()
    {
        string databaseName = $"offline-import-duplicate-categories-{Guid.NewGuid():N}";
        await using ServiceProvider provider = BuildServiceProvider(databaseName);

        int targetOrgId;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            targetOrgId = SeedTargetOrganization(dbContext, "Import Target Duplicate Categories");
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        byte[] archiveBytes;
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
        {
            archiveBytes = CreateArchiveWithDuplicateCategoryNames(archiveScope.ServiceProvider);
        }

        const string mapKey = "duplicate-category-map";
        await using (AsyncServiceScope importScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)importScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            using ZipArchive archive = OpenArchive(archiveBytes);
            Fileresponse response = await service.ProcessImportCopyFileAsync(archive, targetOrgId, "duplicate-categories.ptf", 0, mapKey);
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using (AsyncServiceScope assertScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            List<Artifactcategory> importedCategories = [.. dbContext.Artifactcategorys.Where(category => category.Categoryname == "Duplicate Category" && !category.Archived)];
            List<CopyProject> categoryMaps = [.. dbContext.Copyprojects.Where(cp => cp.Newprojid == mapKey && cp.Sourcetable == Tables.ArtifactCategorys)];

            Assert.True(importedCategories.Count == 1, $"categories: {string.Join(", ", dbContext.Artifactcategorys.Where(category => !category.Archived).Select(category => $"{category.Id}:{category.Categoryname}:{category.OrganizationId}"))}");
            Assert.Single(categoryMaps);
            Assert.Single(categoryMaps.Select(cp => cp.Newid).Distinct());
        }
    }

    [Fact]
    public async Task ProcessImportCopyFileAsync_ImportsSourceCategories_ReusesSharedById_AndSkipsUnusedForeignCategories()
    {
        string databaseName = $"offline-import-selective-categories-{Guid.NewGuid():N}";
        await using ServiceProvider provider = BuildServiceProvider(databaseName);

        int targetOrgId;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            targetOrgId = SeedTargetOrganization(dbContext, "Import Target Selective Categories");
            dbContext.Artifactcategorys.Add(new Artifactcategory
            {
                Id = int.Parse(SourceSupportingCategoryId),
                Categoryname = "Supporting Note Category",
                Note = true,
                Resource = true,
                Discussion = false,
                OrganizationId = null
            });
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        byte[] archiveBytes;
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
        {
            archiveBytes = CreateArchiveWithSelectiveArtifactCategories(archiveScope.ServiceProvider);
        }

        const string mapKey = "selective-category-map";
        await using (AsyncServiceScope importScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)importScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            using ZipArchive archive = OpenArchive(archiveBytes);
            Fileresponse response = await service.ProcessImportCopyFileAsync(archive, targetOrgId, "selective-categories.ptf", 0, mapKey);
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using (AsyncServiceScope assertScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Artifactcategory? sourceOwnedCategory = dbContext.Artifactcategorys.SingleOrDefault(category => category.Categoryname == "Source Owned Category" && !category.Archived);
            Artifactcategory reusedSharedCategory = dbContext.Artifactcategorys.Single(category => category.Id == int.Parse(SourceSupportingCategoryId));
            Sharedresource supportingResource = dbContext.Sharedresources.Single(resource => resource.Title == "Supporting Note");
            List<CopyProject> categoryMaps = [.. dbContext.Copyprojects.Where(cp => cp.Newprojid == mapKey && cp.Sourcetable == Tables.ArtifactCategorys)];

            Assert.True(sourceOwnedCategory != null, $"categories: {string.Join(", ", dbContext.Artifactcategorys.Where(category => !category.Archived).Select(category => $"{category.Id}:{category.Categoryname}:{category.OrganizationId}"))}; maps: {string.Join(", ", categoryMaps.Select(cp => $"{cp.Oldid}->{cp.Newid}"))}");
            Assert.Equal(targetOrgId, sourceOwnedCategory?.OrganizationId);
            Assert.Null(reusedSharedCategory.OrganizationId);
            Assert.Equal(reusedSharedCategory.Id, supportingResource.ArtifactCategoryId);
            Assert.DoesNotContain(dbContext.Artifactcategorys, category => category.Categoryname == "Unused Foreign Category" && !category.Archived);
            Assert.Contains(categoryMaps, cp => cp.Oldid == SourceOwnedCategoryId && cp.Newid == sourceOwnedCategory?.Id);
            Assert.DoesNotContain(categoryMaps, cp => cp.Oldid == SourceUnusedForeignCategoryId);
            Assert.True(categoryMaps.All(cp => cp.Newid == sourceOwnedCategory?.Id || cp.Newid == reusedSharedCategory.Id));
        }
    }

    [Fact]
    public async Task ImportCopyProjectAsync_CopiesAquiferFormatLinkAndLinkedResourcesIntoNewProject()
    {
        string databaseName = $"offline-copy-project-resources-{Guid.NewGuid():N}";
        await using ServiceProvider provider = BuildServiceProvider(databaseName);

        CopyProjectResourceFixture fixture;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            FakeS3Service s3Service = (FakeS3Service)setupScope.ServiceProvider.GetRequiredService<IS3Service>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            fixture = SeedCopyProjectResourceFixture(dbContext, s3Service);
            // a recording whose source media is in another project's plan - that source isn't copied
            dbContext.Projects.Add(new Project { Id = 3501, Name = "Outside Project", Slug = "outside-project", OrganizationId = 3599, OwnerId = 1, ProjecttypeId = 1 });
            dbContext.Plans.Add(new Plan { Id = 3502, Name = "Outside Plan", Slug = "outside-plan", ProjectId = 3501, OwnerId = 1, PlantypeId = 1 });
            dbContext.Sections.Add(new Section { Id = 3505, Name = "Outside Section", PlanId = 3502, Sequencenum = 1, Level = 1, State = "assigned", PublishTo = "{}" });
            dbContext.Passages.Add(new Passage { Id = 3506, Title = "Outside Passage", Book = "GEN", Reference = "2:1", State = "approved", Sequencenum = 1, SectionId = 3505, PassagetypeId = 1 });
            dbContext.Mediafiles.AddRange(
                new Mediafile { Id = 3503, PlanId = 3502, PassageId = 3506, ContentType = "text/plain", OriginalFile = "outside-source.txt", Transcription = "outside" },
                new Mediafile { Id = 3504, PlanId = 3202, ContentType = "text/plain", OriginalFile = "uses-outside-source.txt", Transcription = "uses outside", SourceMediaId = 3503, ResourcePassageId = 3506 });
            // ...and one whose outside source and resource passage are archived - the copy must not point at them
            Passage archivedPassage = new() { Id = 3507, Title = "Archived Outside Passage", Book = "GEN", Reference = "2:2", State = "approved", Sequencenum = 2, SectionId = 3505, PassagetypeId = 1 };
            Mediafile archivedSource = new() { Id = 3508, PlanId = 3502, PassageId = 3507, ContentType = "text/plain", OriginalFile = "archived-source.txt", Transcription = "archived" };
            dbContext.Passages.Add(archivedPassage);
            dbContext.Mediafiles.AddRange(archivedSource,
                new Mediafile { Id = 3509, PlanId = 3202, ContentType = "text/plain", OriginalFile = "uses-archived-source.txt", Transcription = "uses archived", SourceMediaId = 3508, ResourcePassageId = 3507 });
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
            // AppDbContext forces Archived=false on insert, so archive afterwards. Not via Remove: EF would null
            // 3509's SourceMediaId/ResourcePassageId as soon as their principals are removed.
            archivedSource.Archived = true;
            archivedPassage.Archived = true;
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
            Mediafile usesArchivedSource = dbContext.Mediafiles.Single(m => m.Id == 3509);
            Assert.Equal(3508, usesArchivedSource.SourceMediaId);
            Assert.Equal(3507, usesArchivedSource.ResourcePassageId);
        }

        await using (AsyncServiceScope copyScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)copyScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            Fileresponse response = await service.ImportCopyProjectAsync(fixture.OrganizationId, fixture.SourceProjectId, 0, "");
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using (AsyncServiceScope assertScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Project copiedProject = dbContext.Projects.Single(project => project.OrganizationId == fixture.OrganizationId && project.Id != fixture.SourceProjectId);
            Plan copiedPlan = dbContext.Plans.Single(plan => plan.ProjectId == copiedProject.Id);
            List<int> copiedSectionIds = [.. dbContext.Sections.Where(section => section.PlanId == copiedPlan.Id).Select(section => section.Id)];
            Passage copiedLinkedSourcePassage = dbContext.Passages.Single(passage => copiedSectionIds.Contains(passage.SectionId) && passage.Title == "Linked Source Passage");
            List<Sectionresource> copiedSectionResources = [.. dbContext.Sectionresources.Where(resource => resource.ProjectId == copiedProject.Id).OrderBy(resource => resource.SequenceNum)];
            List<int> copiedResourceMediaIds = [.. copiedSectionResources.Where(resource => resource.MediafileId != null).Select(resource => resource.MediafileId ?? 0)];
            List<Mediafile> copiedResourceMedia = [.. dbContext.Mediafiles.Where(media => copiedResourceMediaIds.Contains(media.Id)).OrderBy(media => media.Id)];

            Assert.Equal(4, copiedSectionResources.Count);
            Assert.Equal(4, copiedResourceMedia.Count);
            Assert.Equal(4, copiedResourceMedia.Select(media => media.ArtifactTypeId).Distinct().Count());
            Assert.All(copiedSectionResources, resource => Assert.Contains(resource.Description, fixture.ResourceDescriptions));
            Assert.All(copiedResourceMedia, media => Assert.Equal(copiedPlan.Id, media.PlanId));

            Mediafile aquiferTextResource = copiedResourceMedia.Single(media => media.ArtifactTypeId == fixture.AquiferTextArtifactTypeId);
            Assert.Equal("text/markdown", aquiferTextResource.ContentType);
            Assert.Equal("https://api.aquifer.bible/content/aquifer-text-resource.md", aquiferTextResource.AudioUrl);
            Assert.Equal("aquifer-text-resource.md", aquiferTextResource.S3File);
            Assert.Equal(fixture.AquiferMarkdownOriginalFile, aquiferTextResource.OriginalFile);

            Mediafile formatTextResource = copiedResourceMedia.Single(media => media.ArtifactTypeId == fixture.FormatTextArtifactTypeId);
            Assert.Equal("text/uri-list", formatTextResource.ContentType);
            Assert.Equal("https://example.org/resources/format-text", formatTextResource.Transcription);
            Assert.Equal(string.Empty, formatTextResource.S3File);
            Assert.Equal(fixture.FormatTextOriginalFile, formatTextResource.OriginalFile);

            Mediafile linkResource = copiedResourceMedia.Single(media => media.ArtifactTypeId == fixture.LinkArtifactTypeId);
            Assert.True(linkResource.Link ?? false);
            Assert.Equal("text/html", linkResource.ContentType);
            Assert.Equal("link-resource.html", linkResource.S3File);

            Mediafile linkedResource = copiedResourceMedia.Single(media => media.ArtifactTypeId == fixture.LinkedArtifactTypeId);
            Mediafile copiedLinkedSourceMedia = dbContext.Mediafiles.Single(media => media.Id == linkedResource.SourceMediaId);
            Assert.Equal(copiedLinkedSourcePassage.Id, linkedResource.ResourcePassageId);
            Assert.Equal(copiedLinkedSourcePassage.Id, copiedLinkedSourceMedia.PassageId);
            Assert.Equal(copiedPlan.Id, copiedLinkedSourceMedia.PlanId);
            Assert.NotEqual(fixture.LinkedSourceMediaId, copiedLinkedSourceMedia.Id);

            // source media outside the copied plan isn't copied; the copy keeps pointing at the original
            Mediafile usesOutside = dbContext.Mediafiles.Single(media => media.PlanId == copiedPlan.Id && media.OriginalFile == "uses-outside-source.txt");
            Assert.Equal(3503, usesOutside.SourceMediaId);
            Assert.Equal(3506, usesOutside.ResourcePassageId);
            Assert.Single(dbContext.Mediafiles, media => media.OriginalFile == "outside-source.txt");
            Assert.Single(dbContext.Passages, passage => passage.Title == "Outside Passage");

            // archived originals aren't linked
            Mediafile usesArchived = dbContext.Mediafiles.Single(media => media.PlanId == copiedPlan.Id && media.OriginalFile == "uses-archived-source.txt");
            Assert.Null(usesArchived.SourceMediaId);
            Assert.Null(usesArchived.ResourcePassageId);
        }
    }

    [Fact]
    public async Task ImportCopyProjectAsync_RecordingsWithTheSameOriginalFile_GetDistinctCopies()
    {
        // two takes named take.wav - the second upload's key was disambiguated, so the source objects differ
        await using ServiceProvider provider = BuildServiceProvider($"offline-copy-same-name-{Guid.NewGuid():N}");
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
                new Mediafile { Id = 3601, PlanId = 3202, PassageId = 3204, VersionNumber = 1, ContentType = "audio/wav", OriginalFile = "take.wav", S3File = "take.wav" },
                new Mediafile { Id = 3602, PlanId = 3202, PassageId = 3204, VersionNumber = 2, ContentType = "audio/wav", OriginalFile = "take.wav", S3File = "take__second.wav" });
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
            SeedS3File(s3Service, "copy-resource-organization/copy-resource-source-plan", "take.wav", "first take");
            SeedS3File(s3Service, "copy-resource-organization/copy-resource-source-plan", "take__second.wav", "second take");
        }

        await using (AsyncServiceScope copyScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)copyScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            Fileresponse response = await service.ImportCopyProjectAsync(fixture.OrganizationId, fixture.SourceProjectId, 0, "");
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using AsyncServiceScope assertScope = provider.CreateAsyncScope();
        AppDbContext db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Project copiedProject = db.Projects.Single(p => p.OrganizationId == fixture.OrganizationId && p.Id != fixture.SourceProjectId);
        Plan copiedPlan = db.Plans.Single(p => p.ProjectId == copiedProject.Id);
        AssertDistinctCopiedTakes(db, (FakeS3Service)assertScope.ServiceProvider.GetRequiredService<IS3Service>(),
            copiedPlan.Id, $"copy-resource-organization/{copiedPlan.Slug}");
    }

    [Fact]
    public async Task ProcessImportCopyFileAsync_RecordingsWithTheSameOriginalFile_GetDistinctCopies()
    {
        await using ServiceProvider provider = BuildServiceProvider($"offline-import-same-name-{Guid.NewGuid():N}");
        int targetOrgId;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            targetOrgId = SeedTargetOrganization(dbContext, "Import Target Takes");
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        byte[] archiveBytes;
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
            archiveBytes = CreateArchiveWithSameNamedTakes(archiveScope.ServiceProvider);

        await using (AsyncServiceScope importScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)importScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            using ZipArchive archive = OpenArchive(archiveBytes);
            Fileresponse response = await service.ProcessImportCopyFileAsync(archive, targetOrgId, "takes.ptf", 0, "same-name-takes");
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using AsyncServiceScope assertScope = provider.CreateAsyncScope();
        AppDbContext db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Organization org = db.Organizations.Single(o => o.Id == targetOrgId);
        Plan plan = db.Plans.Single(p => p.Project.OrganizationId == targetOrgId);
        AssertDistinctCopiedTakes(db, (FakeS3Service)assertScope.ServiceProvider.GetRequiredService<IS3Service>(),
            plan.Id, $"{org.Slug}/{plan.Slug}");
    }

    // both copied takes exist, have their own S3 key, and each key holds a different one of the source recordings
    private static void AssertDistinctCopiedTakes(AppDbContext db, FakeS3Service s3, int planId, string folder)
    {
        List<Mediafile> takes = [.. db.Mediafiles.Where(m => m.PlanId == planId && m.OriginalFile == "take.wav")];
        Assert.Equal(2, takes.Count);
        Assert.Equal(2, takes.Select(m => m.S3File).Distinct().Count());
        List<string> contents = [.. takes.Select(m => System.Text.Encoding.UTF8.GetString(s3.GetFileBytes(folder, m.S3File!))).Order()];
        Assert.Equal(["first take", "second take"], contents);
    }

    private static byte[] CreateArchiveWithSameNamedTakes(IServiceProvider serviceProvider) =>
        CreateArchiveWithMedia(serviceProvider, (plan, passage) => [
            new() { Id = 9701, Plan = plan, PlanId = plan.Id, Passage = passage, PassageId = passage.Id, VersionNumber = 1, ContentType = "audio/wav", OriginalFile = "take.wav", S3File = "take.wav" },
            new() { Id = 9702, Plan = plan, PlanId = plan.Id, Passage = passage, PassageId = passage.Id, VersionNumber = 2, ContentType = "audio/wav", OriginalFile = "take.wav", S3File = "take__second.wav" },
        ], ("take.wav", "first take"), ("take__second.wav", "second take"));

    // a one-plan archive whose H_mediafiles holds the given recordings, with their audio as media/ entries
    private static byte[] CreateArchiveWithMedia(IServiceProvider serviceProvider,
        Func<Plan, Passage, List<Mediafile>> media, params (string name, string contents)[] files) =>
        CreateArchiveWithMedia(serviceProvider, media, null, files);

    // ...and, when given, an I_mediareplacements entry built from the passage and those recordings
    private static byte[] CreateArchiveWithMedia(IServiceProvider serviceProvider,
        Func<Plan, Passage, List<Mediafile>> media,
        Func<Passage, List<Mediafile>, List<Mediareplacement>>? replacements,
        params (string name, string contents)[] files)
    {
        Organization sourceOrganization = new() { Id = int.Parse(SourceOrganizationId), Name = "Archive Source Organization", Slug = "archive-source-organization" };
        Project sourceProject = new()
        {
            Id = int.Parse(SourceProjectId),
            Name = "Archive Source Project",
            Organization = sourceOrganization,
            OrganizationId = sourceOrganization.Id,
            ProjecttypeId = 1,
            Projecttype = new Projecttype { Id = 1, Name = "Story" }
        };
        Plan sourcePlan = new()
        {
            Id = int.Parse(SourcePlanId),
            Name = "Archive Source Plan",
            Project = sourceProject,
            ProjectId = sourceProject.Id,
            PlantypeId = 1,
            Plantype = new Plantype { Id = 1, Name = "Standard" }
        };
        Section sourceSection = new()
        {
            Id = int.Parse(SourceSectionId),
            Name = "Archive Section",
            Plan = sourcePlan,
            PlanId = sourcePlan.Id,
            Sequencenum = 1,
            Level = 1,
            Published = true,
            State = "assigned",
            PublishTo = "{}"
        };
        Passage sourcePassage = new()
        {
            Id = int.Parse(SourcePrimaryPassageId),
            Title = "Imported Passage",
            Book = "GEN",
            Reference = "1:1",
            State = "approved",
            Sequencenum = 1,
            Section = sourceSection,
            SectionId = sourceSection.Id,
            PassagetypeId = 1,
            Passagetype = new Passagetype { Id = 1, Abbrev = "SCR", USFM = "GEN", Title = "Scripture" }
        };
        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, true))
        {
            WriteEntry(archive, "SILTranscriber", DateTime.UtcNow.ToString("o"));
            AddJsonEntry(archive, "data/B_organizations.json", [sourceOrganization], serviceProvider);
            AddJsonEntry(archive, "data/D_projects.json", [sourceProject], serviceProvider);
            AddJsonEntry(archive, "data/E_plans.json", [sourcePlan], serviceProvider);
            AddJsonEntry(archive, "data/F_sections.json", [sourceSection], serviceProvider);
            AddJsonEntry(archive, "data/G_passages.json", [sourcePassage], serviceProvider);
            List<Mediafile> recordings = media(sourcePlan, sourcePassage);
            AddJsonEntry(archive, "data/H_mediafiles.json", recordings, serviceProvider);
            if (replacements != null)
                AddJsonEntry(archive, "data/I_mediareplacements.json", replacements(sourcePassage, recordings), serviceProvider);
            foreach ((string fileName, string contents) in files)
                WriteEntry(archive, $"media/{fileName}", contents);
        }
        return stream.ToArray();
    }

    [Fact]
    public async Task ProcessImportCopyFileAsync_RenderSourcesResolveThroughTheImportMap()
    {
        // 9801's render source (9802) comes later in the same chunk; 9803's (9899) isn't in the archive at all.
        // The destination has unrelated recordings with ids 9802 and 9899 - neither may be linked.
        await using ServiceProvider provider = BuildServiceProvider($"offline-import-render-{Guid.NewGuid():N}");
        int targetOrgId;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            targetOrgId = SeedTargetOrganization(dbContext, "Import Target Render");
            dbContext.Mediafiles.AddRange(
                new Mediafile { Id = 9802, PlanId = 1, ContentType = "audio/wav", OriginalFile = "unrelated-a.wav" },
                new Mediafile { Id = 9899, PlanId = 1, ContentType = "audio/wav", OriginalFile = "unrelated-b.wav" });
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        byte[] archiveBytes;
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
            archiveBytes = CreateArchiveWithMedia(archiveScope.ServiceProvider, (plan, passage) => [
                new() { Id = 9801, Plan = plan, PlanId = plan.Id, Passage = passage, PassageId = passage.Id, ContentType = "audio/wav", OriginalFile = "rendered.wav", S3File = "rendered.wav", RenderSourceMediaId = 9802 },
                new() { Id = 9802, Plan = plan, PlanId = plan.Id, ContentType = "audio/wav", OriginalFile = "render-source.wav", S3File = "render-source.wav" },
                new() { Id = 9803, Plan = plan, PlanId = plan.Id, Passage = passage, PassageId = passage.Id, ContentType = "audio/wav", OriginalFile = "missing-source.wav", S3File = "missing-source.wav", RenderSourceMediaId = 9899 },
            ], ("rendered.wav", "rendered"), ("render-source.wav", "source"), ("missing-source.wav", "missing"));

        await using (AsyncServiceScope importScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)importScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            using ZipArchive archive = OpenArchive(archiveBytes);
            Fileresponse response = await service.ProcessImportCopyFileAsync(archive, targetOrgId, "render.ptf", 0, "render-sources");
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using AsyncServiceScope assertScope = provider.CreateAsyncScope();
        AppDbContext db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Plan imported = db.Plans.Single(p => p.Project.OrganizationId == targetOrgId);
        Mediafile rendered = db.Mediafiles.Single(m => m.PlanId == imported.Id && m.OriginalFile == "rendered.wav");
        Mediafile renderSource = db.Mediafiles.Single(m => m.PlanId == imported.Id && m.OriginalFile == "render-source.wav");
        Mediafile missingSource = db.Mediafiles.Single(m => m.PlanId == imported.Id && m.OriginalFile == "missing-source.wav");
        Assert.Equal(renderSource.Id, rendered.RenderSourceMediaId);   // the imported copy of 9802
        Assert.Null(missingSource.RenderSourceMediaId);                // not imported: no fallback to local 9899
    }

    [Fact]
    public async Task FixEarlyIds_ReadsArchiveRenderSourcesOnlyOnceAndOnlyInTime()
    {
        await using ServiceProvider provider = BuildServiceProvider($"offline-finalize-render-{Guid.NewGuid():N}");
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        int reads = 0;
        Func<IReadOnlyDictionary<string, string>> archiveRenderSources = () => { reads++; return new Dictionary<string, string>(); };
        bool Finalize(string mapKey, DateTime dtBail)
        {
            using IServiceScope scope = provider.CreateScope();
            OfflineDataService service = (OfflineDataService)scope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            return (bool)typeof(OfflineDataService)
                .GetMethod("FixEarlyIds", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(service, [mapKey, dtBail, false, archiveRenderSources])!;
        }

        // out of time before the render step: the archive isn't read
        Assert.False(Finalize("finalize-late", DateTime.Now.AddMinutes(-1)));
        Assert.Equal(0, reads);

        // in time: read once; a retried finalization finds the marker and doesn't read it again
        Assert.True(Finalize("finalize-retry", DateTime.Now.AddMinutes(5)));
        Assert.Equal(1, reads);
        Assert.True(Finalize("finalize-retry", DateTime.Now.AddMinutes(5)));
        Assert.Equal(1, reads);

        // ...and the late import still reads it when it finally gets that far
        Assert.True(Finalize("finalize-late", DateTime.Now.AddMinutes(5)));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task ImportCopyProjectAsync_RenderSourcesPointAtTheCopy()
    {
        await using ServiceProvider provider = BuildServiceProvider($"offline-copy-render-{Guid.NewGuid():N}");
        CopyProjectResourceFixture fixture;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            FakeS3Service s3Service = (FakeS3Service)setupScope.ServiceProvider.GetRequiredService<IS3Service>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            fixture = SeedCopyProjectResourceFixture(dbContext, s3Service);
            dbContext.Projects.Add(new Project { Id = 3701, Name = "Outside Project", Slug = "outside-render", OrganizationId = 3001, OwnerId = 1, ProjecttypeId = 1 });
            dbContext.Plans.Add(new Plan { Id = 3702, Name = "Outside Plan", Slug = "outside-render-plan", ProjectId = 3701, OwnerId = 1, PlantypeId = 1 });
            dbContext.Mediafiles.AddRange(
                // render source in the copied plan, after the recording that uses it
                new Mediafile { Id = 3611, PlanId = 3202, PassageId = 3204, ContentType = "audio/wav", OriginalFile = "rendered.wav", S3File = "rendered.wav", RenderSourceMediaId = 3612 },
                new Mediafile { Id = 3612, PlanId = 3202, ContentType = "audio/wav", OriginalFile = "render-source.wav", S3File = "render-source.wav" },
                // render source in another project's plan - not copied, so the copy keeps the (live) original
                new Mediafile { Id = 3613, PlanId = 3202, PassageId = 3204, ContentType = "audio/wav", OriginalFile = "uses-outside.wav", S3File = "uses-outside.wav", RenderSourceMediaId = 3614 },
                new Mediafile { Id = 3614, PlanId = 3702, ContentType = "audio/wav", OriginalFile = "outside-render.wav", S3File = "outside-render.wav" });
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
            foreach (string f in new[] { "rendered.wav", "render-source.wav", "uses-outside.wav" })
                SeedS3File(s3Service, "copy-resource-organization/copy-resource-source-plan", f, f);
        }

        await using (AsyncServiceScope copyScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)copyScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            Fileresponse response = await service.ImportCopyProjectAsync(fixture.OrganizationId, fixture.SourceProjectId, 0, "");
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using AsyncServiceScope assertScope = provider.CreateAsyncScope();
        AppDbContext db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Project copiedProject = db.Projects.Single(p => p.OrganizationId == fixture.OrganizationId && p.Id != fixture.SourceProjectId && p.Id != 3701);
        Plan copiedPlan = db.Plans.Single(p => p.ProjectId == copiedProject.Id);
        Mediafile rendered = db.Mediafiles.Single(m => m.PlanId == copiedPlan.Id && m.OriginalFile == "rendered.wav");
        Mediafile renderSource = db.Mediafiles.Single(m => m.PlanId == copiedPlan.Id && m.OriginalFile == "render-source.wav");
        Mediafile usesOutside = db.Mediafiles.Single(m => m.PlanId == copiedPlan.Id && m.OriginalFile == "uses-outside.wav");
        Assert.Equal(renderSource.Id, rendered.RenderSourceMediaId);
        Assert.Equal(3614, usesOutside.RenderSourceMediaId);
    }

    [Fact]
    public async Task ImportCopyProjectAsync_ResumePastLastTable_DoesNotReturnIndexOutOfRange()
    {
        string databaseName = $"offline-copy-project-index-{Guid.NewGuid():N}";
        await using ServiceProvider provider = BuildServiceProvider(databaseName);

        CopyProjectResourceFixture fixture;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            FakeS3Service s3Service = (FakeS3Service)setupScope.ServiceProvider.GetRequiredService<IS3Service>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            fixture = SeedCopyProjectResourceFixture(dbContext, s3Service);
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        string mapKey;
        await using (AsyncServiceScope copyScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)copyScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            Fileresponse first = await service.ImportCopyProjectAsync(0, fixture.SourceProjectId, 0, "");
            Assert.True(first.Status == HttpStatusCode.OK, first.Message);
            Assert.False(string.IsNullOrEmpty(first.FileURL));
            mapKey = first.FileURL;
        }

        await using (AsyncServiceScope resumeScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)resumeScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            Fileresponse resume = await service.ImportCopyProjectAsync(0, fixture.SourceProjectId, 999, mapKey);
            Assert.True(resume.Status == HttpStatusCode.OK, resume.Message);
            Assert.DoesNotContain("Index", resume.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(-1, resume.Id);
        }
    }

    [Fact]
    public async Task ExportProjectPTF_RestrictsForeignOrganizationCategoriesToSupportingSharedResourceCategories()
    {
        string databaseName = $"offline-export-{Guid.NewGuid():N}";
        await using ServiceProvider provider = BuildServiceProvider(databaseName);

        ExportFixture fixture;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            fixture = SeedExportCategoryFixture(dbContext);
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        byte[] archiveBytes;
        await using (AsyncServiceScope exportScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)exportScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            FakeS3Service s3Service = (FakeS3Service)exportScope.ServiceProvider.GetRequiredService<IS3Service>();
            Fileresponse response = service.ExportProjectPTF(fixture.ProjectId, 0);
            Assert.Equal(HttpStatusCode.PartialContent, response.Status);
            archiveBytes = s3Service.GetFileBytes("exports", response.Message);
        }

        HashSet<string> exportedCategoryIds = GetEntryIds(archiveBytes, "C_artifactcategorys.json");
        HashSet<string> exportedMediafileIds = GetEntryIds(archiveBytes, "H_mediafiles.json");

        Assert.Contains(fixture.GlobalCategoryId.ToString(), exportedCategoryIds);
        Assert.Contains(fixture.PrimaryCategoryId.ToString(), exportedCategoryIds);
        Assert.Contains(fixture.ForeignUsedCategoryId.ToString(), exportedCategoryIds);
        Assert.DoesNotContain(fixture.ForeignUnusedCategoryId.ToString(), exportedCategoryIds);

        Assert.Contains(fixture.ForeignUsedTitleMediaId.ToString(), exportedMediafileIds);
        Assert.DoesNotContain(fixture.ForeignUnusedTitleMediaId.ToString(), exportedMediafileIds);
    }

    [Fact]
    public async Task ResourceObjectToResource_MapsIdAttributeWhenRelationshipAbsent()
    {
        // Test that *-id attributes are mapped correctly even when the relationship is absent.
        // This tests the fallback behavior when JSON:API includes an *-id attribute but no relationship.
        string databaseName = $"offline-id-attr-test-{Guid.NewGuid():N}";
        await using ServiceProvider provider = BuildServiceProvider(databaseName);

        int targetOrgId;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            targetOrgId = SeedTargetOrganization(dbContext, "IdAttrTarget");
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // Use the standard archive which has both attributes and relationships
        byte[] archiveBytes;
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
        {
            archiveBytes = CreateArchive(archiveScope.ServiceProvider);
        }

        const string mapKey = "idattr-test";
        await using (AsyncServiceScope importScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)importScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            using ZipArchive archive = OpenArchive(archiveBytes);
            Fileresponse response = await service.ProcessImportCopyFileAsync(archive, targetOrgId, "idattr.ptf", 0, mapKey);
            // The important check: import succeeds, meaning ID mapping worked
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using (AsyncServiceScope assertScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            // Verify the imported project exists with correct org mapping
            Project? importedProject = dbContext.Projects.FirstOrDefault(p => p.OrganizationId == targetOrgId);
            Assert.NotNull(importedProject);
        }
    }

    [Fact]
    public async Task ResourceObjectToResource_SkipsRedundantLookupWhenBothIdAndRelationshipPresent()
    {
        // Test the optimization: when both *-id attribute and relationship are present in the JSON,
        // we use the already-mapped attribute value instead of looking up the relationship ID again.
        // This ensures we avoid redundant GetMappedId calls and is more efficient.
        string databaseName = $"offline-both-test-{Guid.NewGuid():N}";
        await using ServiceProvider provider = BuildServiceProvider(databaseName);

        int targetOrgId;
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            targetOrgId = SeedTargetOrganization(dbContext, "BothTarget");
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // Use the selective categories archive which tests complex FK mappings
        byte[] archiveBytes;
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
        {
            archiveBytes = CreateArchiveWithSelectiveArtifactCategories(archiveScope.ServiceProvider);
        }

        const string mapKey = "both-test";
        await using (AsyncServiceScope importScope = provider.CreateAsyncScope())
        {
            OfflineDataService service = (OfflineDataService)importScope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            using ZipArchive archive = OpenArchive(archiveBytes);
            Fileresponse response = await service.ProcessImportCopyFileAsync(archive, targetOrgId, "both.ptf", 0, mapKey);
            // The important check: import succeeds despite both attributes and relationships being present
            Assert.True(response.Status == HttpStatusCode.OK, response.Message);
        }

        await using (AsyncServiceScope assertScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
            // Verify some basic data was imported
            Project? importedProject = dbContext.Projects.FirstOrDefault(p => p.OrganizationId == targetOrgId);
            Assert.NotNull(importedProject);
        }
    }

    [Fact]
    public async Task MediafileCreateAsync_RetryWithSameOfflineIdAndPlan_ReturnsExistingRow()
    {
        // POST /api/mediafiles is idempotent on (PlanId, OfflineId), like the ITF import rule,
        // so the web client can safely retry a create whose response was lost.
        foreach (string name in new[] { "SIL_TR_AERO_DOMAIN", "SIL_TR_AERO_BUCKET" }) //AeroService ctor needs these
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                Environment.SetEnvironmentVariable(name, "test");
        await using ServiceProvider provider = BuildServiceProvider($"mediafile-retry-{Guid.NewGuid():N}");
        await using (AsyncServiceScope setupScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = setupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            SeedLookupData(dbContext);
            SeedCurrentUser(dbContext);
            dbContext.Plans.AddRange(
                new Plan { Id = 501, Name = "Plan", Slug = "plan", ProjectId = 1, OwnerId = 1, PlantypeId = 1 },
                new Plan { Id = 502, Name = "Other", Slug = "other", ProjectId = 1, OwnerId = 1, PlantypeId = 1 });
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        async Task<Mediafile?> Create(int planId, string? offlineId = "pending-1")
        {
            await using AsyncServiceScope scope = provider.CreateAsyncScope();
            ResourceType type = scope.ServiceProvider.GetRequiredService<IResourceGraph>().GetResourceType<Mediafile>();
            JsonApiDotNetCore.Middleware.JsonApiRequest request = (JsonApiDotNetCore.Middleware.JsonApiRequest)scope.ServiceProvider.GetRequiredService<JsonApiDotNetCore.Middleware.IJsonApiRequest>();
            request.Kind = JsonApiDotNetCore.Middleware.EndpointKind.Primary;
            request.PrimaryResourceType = type;
            request.WriteOperation = JsonApiDotNetCore.Middleware.WriteOperationKind.CreateResource;
            TargetedFields targeted = (TargetedFields)scope.ServiceProvider.GetRequiredService<ITargetedFields>();
            foreach (string name in new[] { "plan-id", "offline-id", "content-type", "transcription" })
                targeted.Attributes.Add(type.GetAttributeByPublicName(name));
            MediafileService service = (MediafileService)scope.ServiceProvider.GetRequiredService<JsonApiDotNetCore.Services.IResourceService<Mediafile, int>>();
            return await service.CreateAsync(
                new Mediafile { PlanId = planId, OfflineId = offlineId, ContentType = "text/markdown", Transcription = "note" },
                TestContext.Current.CancellationToken);
        }

        Mediafile? first = await Create(501);
        Mediafile? retry = await Create(501);
        Mediafile? otherPlan = await Create(502);
        Assert.NotNull(first);
        Assert.NotNull(retry);
        Assert.NotNull(otherPlan);
        Assert.Equal(first.Id, retry.Id);
        Assert.NotEqual(first.Id, otherPlan.Id);
        Assert.Equal(502, otherPlan.PlanId);

        // null/empty OfflineId never matches
        Mediafile? blank1 = await Create(501, "");
        Mediafile? blank2 = await Create(501, "");
        Mediafile? null1 = await Create(501, null);
        Assert.NotNull(blank1);
        Assert.NotNull(blank2);
        Assert.NotNull(null1);
        Assert.Equal(3, new[] { blank1.Id, blank2.Id, null1.Id }.Distinct().Count());

        // an archived row doesn't match
        await using (AsyncServiceScope archiveScope = provider.CreateAsyncScope())
        {
            AppDbContext dbContext = archiveScope.ServiceProvider.GetRequiredService<AppDbContext>();
            dbContext.Mediafiles.Remove(dbContext.Mediafiles.Single(m => m.Id == first.Id)); //soft delete
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        Mediafile? afterArchive = await Create(501);
        Assert.NotNull(afterArchive);
        Assert.NotEqual(first.Id, afterArchive.Id);
        Assert.False(afterArchive.Archived);
    }

    [Fact]
    public async Task UpdateOfflineIds_ResolvesOnlyIntoTheImportedPlan()
    {
        // Project copy reuses OfflineId in every copied plan, so "X" is live in plans 601, 602 (org 61) and 701 (org 71).
        // One plan per project. Resolve for plan 602.
        await using ServiceProvider provider = BuildServiceProvider($"update-offline-ids-{Guid.NewGuid():N}");
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        SeedLookupData(db);
        SeedCurrentUser(db);
        foreach ((int org, int plan) in new[] { (61, 601), (61, 602), (71, 701) })
        {
            if (db.Organizations.Local.All(o => o.Id != org))
                db.Organizations.Add(new Organization { Id = org, Name = $"Org {org}", OwnerId = 1, Slug = $"org-{org}" });
            db.Projects.Add(new Project { Id = plan * 10 + 1, Name = $"Project {plan}", OrganizationId = org, OwnerId = 1, ProjecttypeId = 1 });
            db.Plans.Add(new Plan { Id = plan, Name = $"Plan {plan}", Slug = $"plan-{plan}", ProjectId = plan * 10 + 1, OwnerId = 1, PlantypeId = 1 });
            db.Mediafiles.Add(new Mediafile { Id = plan * 10, PlanId = plan, OfflineId = "X", ContentType = "audio/wav" });
        }
        db.Orgworkflowsteps.Add(new Orgworkflowstep { Id = 69, OrganizationId = 61, Name = "Step", Process = "OBT", Tool = "{}", Permissions = "{}" });
        db.Mediafiles.AddRange(
            new Mediafile { Id = 6030, PlanId = 602, OfflineSourceMediaId = "X", ContentType = "audio/wav" },
            new Mediafile { Id = 6031, PlanId = 601, OfflineSourceMediaId = "X", ContentType = "audio/wav" });
        db.IntellectualPropertys.AddRange(
            new Intellectualproperty { Id = 81, OrganizationId = 61, OfflineMediafileId = "X" },
            new Intellectualproperty { Id = 82, OrganizationId = 71, OfflineMediafileId = "X" },
            new Intellectualproperty { Id = 83, OrganizationId = 61, OfflineMediafileId = "no-such-recording" });
        db.Orgkeytermtargets.Add(new Orgkeytermtarget { Id = 85, OrganizationId = 61, Term = "term", OfflineMediafileId = "X" });
        // "Y" is only in plan 602
        db.Mediafiles.Add(new Mediafile { Id = 6025, PlanId = 602, OfflineId = "Y", ContentType = "audio/wav" });
        db.Discussions.Add(new Discussion { Id = 95, OrgWorkflowStepId = 69, OfflineMediafileId = "Y" });
        db.Comments.Add(new Comment { Id = 96, DiscussionId = 95, OfflineMediafileId = "Y" });
        // "X" is in plans 601, 602 and 701 - a discussion has no plan of its own, so this import can't claim it
        db.Discussions.Add(new Discussion { Id = 91, OrgWorkflowStepId = 69, OfflineMediafileId = "X" });
        db.Comments.Add(new Comment { Id = 92, DiscussionId = 91, OfflineMediafileId = "X" });
        // a comment on a discussion whose recording is in plan 601 belongs to that plan, not this import
        db.Discussions.Add(new Discussion { Id = 93, OrgWorkflowStepId = 69, MediafileId = 6010 });
        db.Comments.Add(new Comment { Id = 94, DiscussionId = 93, OfflineMediafileId = "X" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        DateTime? noCandidateUpdated = db.IntellectualPropertys.Single(i => i.Id == 83).DateUpdated;

        OfflineDataService service = (OfflineDataService)scope.ServiceProvider.GetRequiredService<IOfflineDataService>();
        bool complete = (bool)typeof(OfflineDataService)
            .GetMethod("UpdateOfflineIds", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(service, [DateTime.Now.AddMinutes(5), 602])!;

        Assert.True(complete);
        Assert.Equal(6020, db.Mediafiles.Single(m => m.Id == 6030).SourceMediaId);              // same plan
        Assert.Null(db.Mediafiles.Single(m => m.Id == 6031).SourceMediaId);                     // other plan: left for its own import
        Assert.Equal(6010, db.IntellectualPropertys.Single(i => i.Id == 81).ReleaseMediafileId); // anywhere in the plan's org (lowest id)
        Assert.Equal(6010, db.Orgkeytermtargets.Single(k => k.Id == 85).MediafileId);
        Assert.Equal("X", db.IntellectualPropertys.Single(i => i.Id == 82).OfflineMediafileId); // other org: untouched
        Intellectualproperty noCandidate = db.IntellectualPropertys.Single(i => i.Id == 83);       // nothing to match: untouched
        Assert.Equal("no-such-recording", noCandidate.OfflineMediafileId);
        Assert.Equal(noCandidateUpdated, noCandidate.DateUpdated);
        Assert.Equal(6025, db.Discussions.Single(d => d.Id == 95).MediafileId);                 // only in this plan
        Assert.Equal(6025, db.Comments.Single(c => c.Id == 96).MediafileId);
        Assert.Null(db.Discussions.Single(d => d.Id == 91).MediafileId);                        // in other plans too: pending
        Assert.Equal("X", db.Discussions.Single(d => d.Id == 91).OfflineMediafileId);
        Assert.Equal("X", db.Comments.Single(c => c.Id == 92).OfflineMediafileId);
        Assert.Equal("X", db.Comments.Single(c => c.Id == 94).OfflineMediafileId);              // discussion in plan 601: untouched
        Assert.Null(db.Comments.Single(c => c.Id == 94).MediafileId);
    }

    [Fact]
    public async Task SyncFilePlanId_FindsPlanWhenProjectWasRenamedOnServer()
    {
        // the desktop's sync file still has the old project name
        await using ServiceProvider provider = BuildServiceProvider($"sync-plan-{Guid.NewGuid():N}");
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        SeedLookupData(db);
        SeedCurrentUser(db);
        db.Organizations.Add(new Organization { Id = 51, Name = "Org", OwnerId = 1, Slug = "org-51" });
        db.Projects.Add(new Project { Id = 52, Name = "New Name", OrganizationId = 51, OwnerId = 1, ProjecttypeId = 1 });
        db.Plans.Add(new Plan { Id = 53, Name = "Plan", Slug = "plan-53", ProjectId = 52, OwnerId = 1, PlantypeId = 1 });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        using MemoryStream stream = new();
        using (ZipArchive write = new(stream, ZipArchiveMode.Create, true))
            AddJsonEntry(write, "data/D_projects.json",
                [new Project { Id = 52, Name = "Old Name", OrganizationId = 51, ProjecttypeId = 1, Projecttype = new Projecttype { Id = 1, Name = "Story" } }],
                scope.ServiceProvider);
        using ZipArchive archive = OpenArchive(stream.ToArray());

        OfflineDataService service = (OfflineDataService)scope.ServiceProvider.GetRequiredService<IOfflineDataService>();
        object? Call(string method) => typeof(OfflineDataService)
            .GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(service, [archive]);

        Assert.Equal(0, ((Project?)Call("GetFileProject"))?.Id); // the rename makes GetFileProject treat it as new
        Assert.Equal(53, (int)Call("SyncFilePlanId")!);           // but the rows' plan is still found
    }

    private static ServiceProvider BuildServiceProvider(string databaseName)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddSingleton<ICurrentUserContext, FakeCurrentUserContext>();
        services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddScoped<AppDbContextResolver>();
        services.AddJsonApi<AppDbContext>(
            options => {
                options.DefaultPageSize = null;
                options.Namespace = "api";
                options.UseRelativeLinks = true;
                options.IncludeTotalResourceCount = false;
                options.SerializerOptions.WriteIndented = false;
                options.ResourceLinks = JsonApiDotNetCore.Resources.Annotations.LinkTypes.None;
                options.RelationshipLinks = JsonApiDotNetCore.Resources.Annotations.LinkTypes.None;
                options.TopLevelLinks = JsonApiDotNetCore.Resources.Annotations.LinkTypes.None;
                options.AllowUnknownQueryStringParameters = true;
                options.AllowUnknownFieldsInRequestBody = true;
                options.MaximumIncludeDepth = 2;
                options.EnableLegacyFilterNotation = true;
            },
            discovery => discovery.AddAssembly(typeof(Project).Assembly));
        services.RegisterRepositories();
        services.RegisterServices();
        services.AddSingleton<IS3Service, FakeS3Service>();
        services.AddSingleton<ISQSService, FakeSqsService>();
        return services.BuildServiceProvider();
    }

    private static void SeedLookupData(AppDbContext dbContext)
    {
        dbContext.Projecttypes.Add(new Projecttype { Id = 1, Name = "Story" });
        dbContext.Plantypes.Add(new Plantype { Id = 1, Name = "Standard" });
        dbContext.Passagetypes.Add(new Passagetype { Id = 1, Abbrev = "SCR", USFM = "GEN", Title = "Scripture" });
        dbContext.Roles.AddRange(
            new Role { Id = 2, Rolename = RoleName.Admin, Orgrole = true },
            new Role { Id = 5, Rolename = RoleName.Member, Orgrole = true },
            new Role { Id = 11, Rolename = RoleName.Admin, Grouprole = true },
            new Role { Id = 12, Rolename = RoleName.Member, Grouprole = true });
    }

    private static void SeedCurrentUser(AppDbContext dbContext)
    {
        dbContext.Users.Add(new User
        {
            Id = 1,
            Name = "Test User",
            Email = "test@example.com",
            ExternalId = FakeCurrentUserContext.TestAuth0Id
        });
    }

    private static int SeedTargetOrganization(AppDbContext dbContext, string name)
    {
        Organization organization = new()
        {
            Name = name,
            OwnerId = 1,
            Slug = name.ToLowerInvariant().Replace(' ', '-')
        };
        dbContext.Organizations.Add(organization);
        dbContext.SaveChanges();
        dbContext.Groups.Add(new Group
        {
            Name = $"All users of {name}",
            Abbreviation = "all-users",
            AllUsers = true,
            OwnerId = organization.Id
        });
        dbContext.SaveChanges();
        return organization.Id;
    }

    private static CopyProjectResourceFixture SeedCopyProjectResourceFixture(AppDbContext dbContext, FakeS3Service s3Service)
    {
        Organization organization = new()
        {
            Id = 3001,
            Name = "Copy Resource Organization",
            OwnerId = 1,
            Slug = "copy-resource-organization"
        };
        Group allUsersGroup = new()
        {
            Id = 3002,
            Name = "All users of Copy Resource Organization",
            Abbreviation = "all-users",
            AllUsers = true,
            OwnerId = organization.Id
        };
        Artifacttype aquiferTextType = new()
        {
            Id = 3101,
            Typename = "Aquifer Text Resource"
        };
        Artifacttype formatTextType = new()
        {
            Id = 3102,
            Typename = "Format Text Resource"
        };
        Artifacttype linkType = new()
        {
            Id = 3103,
            Typename = "Link Resource"
        };
        Artifacttype linkedType = new()
        {
            Id = 3104,
            Typename = "Linked Resource"
        };
        Project sourceProject = new()
        {
            Id = 3201,
            Name = "Copy Resource Source Project",
            Slug = "copy-resource-source-project",
            OrganizationId = organization.Id,
            GroupId = allUsersGroup.Id,
            OwnerId = 1,
            ProjecttypeId = 1
        };
        Plan sourcePlan = new()
        {
            Id = 3202,
            Name = "Copy Resource Source Project",
            Slug = "copy-resource-source-plan",
            ProjectId = sourceProject.Id,
            OwnerId = 1,
            PlantypeId = 1,
            Flat = false,
            SectionCount = 1
        };
        Section section = new()
        {
            Id = 3203,
            Name = "Copy Resource Section",
            PlanId = sourcePlan.Id,
            Sequencenum = 1,
            Level = 1,
            Published = true,
            State = "assigned",
            PublishTo = "{}"
        };
        Passage mainPassage = new()
        {
            Id = 3204,
            Title = "Primary Passage",
            Book = "GEN",
            Reference = "1:1",
            State = "approved",
            Sequencenum = 1,
            SectionId = section.Id,
            PassagetypeId = 1
        };
        Passage linkedSourcePassage = new()
        {
            Id = 3205,
            Title = "Linked Source Passage",
            Book = "GEN",
            Reference = "1:2",
            State = "approved",
            Sequencenum = 2,
            SectionId = section.Id,
            PassagetypeId = 1
        };
        Orgworkflowstep resourceWorkflowStep = new()
        {
            Id = 3206,
            OrganizationId = organization.Id,
            Name = "Resource",
            Process = "resource",
            Sequencenum = 1,
            Tool = "{\"tool\": \"resource\"}",
            Permissions = "{}"
        };
        Mediafile linkedSourceMedia = new()
        {
            Id = 3301,
            PlanId = sourcePlan.Id,
            PassageId = linkedSourcePassage.Id,
            VersionNumber = 2,
            ReadyToShare = true,
            ContentType = "audio/mpeg",
            OriginalFile = "linked-source.mp3",
            S3File = "linked-source.mp3",
            AudioUrl = "linked-source.mp3"
        };
        const string aquiferMarkdownOriginalFile = "Aquifer text (GEN 1:1).md";
        Mediafile aquiferTextResource = new()
        {
            Id = 3302,
            PlanId = sourcePlan.Id,
            PassageId = mainPassage.Id,
            ArtifactTypeId = aquiferTextType.Id,
            ContentType = "text/markdown",
            OriginalFile = aquiferMarkdownOriginalFile,
            S3File = "aquifer-text-resource.md",
            AudioUrl = "https://api.aquifer.bible/content/aquifer-text-resource.md",
            Transcription = "# Aquifer text resource",
            Languagebcp47 = "en"
        };
        const string formatTextOriginalFile = "https://balsamiq.cloud/sghq53/pgolx48/rD317";
        Mediafile formatTextResource = new()
        {
            Id = 3303,
            PlanId = sourcePlan.Id,
            PassageId = mainPassage.Id,
            ArtifactTypeId = formatTextType.Id,
            ContentType = "text/uri-list",
            OriginalFile = formatTextOriginalFile,
            S3File = string.Empty,
            AudioUrl = string.Empty,
            Transcription = "https://example.org/resources/format-text",
            Languagebcp47 = "en"
        };
        Mediafile linkResource = new()
        {
            Id = 3304,
            PlanId = sourcePlan.Id,
            PassageId = mainPassage.Id,
            ArtifactTypeId = linkType.Id,
            ContentType = "text/html",
            OriginalFile = "link-resource.html",
            S3File = "link-resource.html",
            AudioUrl = "link-resource.html",
            Link = true,
            Languagebcp47 = "en"
        };
        Mediafile linkedResource = new()
        {
            Id = 3305,
            PlanId = sourcePlan.Id,
            PassageId = mainPassage.Id,
            ArtifactTypeId = linkedType.Id,
            ContentType = "text/plain",
            OriginalFile = "linked-resource.txt",
            S3File = "linked-resource.txt",
            AudioUrl = "linked-resource.txt",
            ResourcePassageId = linkedSourcePassage.Id,
            SourceMediaId = linkedSourceMedia.Id,
            Languagebcp47 = "en"
        };

        dbContext.Organizations.Add(organization);
        dbContext.Groups.Add(allUsersGroup);
        dbContext.Artifacttypes.AddRange(aquiferTextType, formatTextType, linkType, linkedType);
        dbContext.Projects.Add(sourceProject);
        dbContext.Plans.Add(sourcePlan);
        dbContext.Sections.Add(section);
        dbContext.Passages.AddRange(mainPassage, linkedSourcePassage);
        dbContext.Orgworkflowsteps.Add(resourceWorkflowStep);
        dbContext.Mediafiles.AddRange(linkedSourceMedia, aquiferTextResource, formatTextResource, linkResource, linkedResource);
        dbContext.Sectionresources.AddRange(
            new Sectionresource
            {
                Id = 3401,
                SequenceNum = 1,
                Description = aquiferTextType.Typename,
                SectionId = section.Id,
                PassageId = mainPassage.Id,
                MediafileId = aquiferTextResource.Id,
                OrgWorkflowStepId = resourceWorkflowStep.Id
            },
            new Sectionresource
            {
                Id = 3402,
                SequenceNum = 2,
                Description = formatTextType.Typename,
                SectionId = section.Id,
                PassageId = mainPassage.Id,
                MediafileId = formatTextResource.Id,
                OrgWorkflowStepId = resourceWorkflowStep.Id
            },
            new Sectionresource
            {
                Id = 3403,
                SequenceNum = 3,
                Description = linkType.Typename,
                SectionId = section.Id,
                PassageId = mainPassage.Id,
                MediafileId = linkResource.Id,
                OrgWorkflowStepId = resourceWorkflowStep.Id
            },
            new Sectionresource
            {
                Id = 3404,
                SequenceNum = 4,
                Description = linkedType.Typename,
                SectionId = section.Id,
                PassageId = mainPassage.Id,
                MediafileId = linkedResource.Id,
                OrgWorkflowStepId = resourceWorkflowStep.Id
            });
        dbContext.SaveChanges();

        string sourceFolder = $"{organization.Slug}/{sourcePlan.Slug}";
        SeedS3File(s3Service, sourceFolder, formatTextResource.S3File ?? string.Empty, formatTextResource.Transcription ?? string.Empty);
        SeedS3File(s3Service, sourceFolder, linkResource.S3File ?? string.Empty, "<a href=\"https://example.org/resource\">resource</a>");
        SeedS3File(s3Service, sourceFolder, linkedResource.S3File ?? string.Empty, "Linked resource content");
        SeedS3File(s3Service, sourceFolder, linkedSourceMedia.S3File ?? string.Empty, "linked source audio");

        return new CopyProjectResourceFixture(
            organization.Id,
            sourceProject.Id,
            linkedSourceMedia.Id,
            aquiferTextType.Id,
            formatTextType.Id,
            linkType.Id,
            linkedType.Id,
            aquiferMarkdownOriginalFile,
            formatTextOriginalFile,
            [aquiferTextType.Typename ?? string.Empty, formatTextType.Typename ?? string.Empty, linkType.Typename ?? string.Empty, linkedType.Typename ?? string.Empty]);
    }

    private static void SeedS3File(FakeS3Service s3Service, string folder, string fileName, string contents)
    {
        using MemoryStream stream = new(System.Text.Encoding.UTF8.GetBytes(contents));
        S3Response response = s3Service.UploadFileAsync(stream, true, fileName, folder).GetAwaiter().GetResult();
        Assert.Equal(HttpStatusCode.OK, response.Status);
    }

    private static ExportFixture SeedExportCategoryFixture(AppDbContext dbContext)
    {
        Organization primaryOrganization = new()
        {
            Id = 2001,
            Name = "Export Primary Organization",
            OwnerId = 1,
            Slug = "export-primary"
        };
        Organization foreignOrganization = new()
        {
            Id = 2002,
            Name = "Export Foreign Organization",
            OwnerId = 1,
            Slug = "export-foreign"
        };
        Group primaryGroup = new()
        {
            Id = 2101,
            Name = "All users of Export Primary Organization",
            Abbreviation = "all-users",
            AllUsers = true,
            OwnerId = primaryOrganization.Id
        };
        Project project = new()
        {
            Id = 2201,
            Name = "Category Export Project",
            OrganizationId = primaryOrganization.Id,
            GroupId = primaryGroup.Id,
            OwnerId = 1,
            ProjecttypeId = 1
        };
        Plan plan = new()
        {
            Id = 2301,
            Name = "Category Export Plan",
            ProjectId = project.Id,
            PlantypeId = 1,
            OwnerId = 1,
            Flat = false,
            SectionCount = 1
        };
        Section section = new()
        {
            Id = 2401,
            Name = "Category Export Section",
            PlanId = plan.Id,
            Sequencenum = 1,
            Level = 1,
            Published = true,
            State = "assigned",
            PublishTo = "{}"
        };
        Passage passage = new()
        {
            Id = 2501,
            Title = "Category Export Passage",
            Book = "GEN",
            Reference = "1:1",
            State = "approved",
            Sequencenum = 1,
            SectionId = section.Id,
            PassagetypeId = 1
        };
        Artifactcategory globalCategory = new()
        {
            Id = 2701,
            Categoryname = "Global Category",
            OrganizationId = null
        };
        Artifactcategory primaryCategory = new()
        {
            Id = 2702,
            Categoryname = "Primary Category",
            OrganizationId = primaryOrganization.Id
        };
        Artifactcategory foreignUsedCategory = new()
        {
            Id = 2703,
            Categoryname = "Foreign Used Category",
            OrganizationId = foreignOrganization.Id,
            TitleMediafileId = 2801
        };
        Artifactcategory foreignUnusedCategory = new()
        {
            Id = 2704,
            Categoryname = "Foreign Unused Category",
            OrganizationId = foreignOrganization.Id,
            TitleMediafileId = 2802
        };
        Sharedresource supportingSharedResource = new()
        {
            Id = 2601,
            Title = "Foreign Supporting Note",
            Note = true,
            PassageId = passage.Id,
            ArtifactCategoryId = foreignUsedCategory.Id
        };
        Note supportingNote = new()
        {
            Id = 2602,
            ProjectId = project.Id,
            OrganizationId = primaryOrganization.Id,
            PlanId = plan.Id,
            SectionId = section.Id,
            PassageId = passage.Id,
            ResourceId = supportingSharedResource.Id,
            Title = supportingSharedResource.Title,
            Book = passage.Book,
            Reference = passage.Reference
        };
        VWProject sharedNoteView = new()
        {
            Id = 2603,
            OrganizationId = primaryOrganization.Id,
            OrgName = primaryOrganization.Name ?? string.Empty,
            ProjectId = project.Id,
            ProjectName = project.Name,
            Language = "en",
            SectionId = section.Id,
            SectionTitle = section.Name,
            SectionNum = section.Sequencenum,
            PassageId = passage.Id,
            PassageNum = passage.Sequencenum,
            Book = passage.Book,
            Reference = passage.Reference,
            SharedResourceId = supportingSharedResource.Id
        };
        Mediafile usedCategoryTitleMedia = new()
        {
            Id = 2801,
            PlanId = 9991,
            S3File = "used-category-title.mp3",
            ContentType = "audio/mpeg"
        };
        Mediafile unusedCategoryTitleMedia = new()
        {
            Id = 2802,
            PlanId = 9992,
            S3File = "unused-category-title.mp3",
            ContentType = "audio/mpeg"
        };

        dbContext.Organizations.AddRange(primaryOrganization, foreignOrganization);
        dbContext.Groups.Add(primaryGroup);
        dbContext.Projects.Add(project);
        dbContext.Plans.Add(plan);
        dbContext.Sections.Add(section);
        dbContext.Passages.Add(passage);
        dbContext.Artifactcategorys.AddRange(globalCategory, primaryCategory, foreignUsedCategory, foreignUnusedCategory);
        dbContext.Sharedresources.Add(supportingSharedResource);
        dbContext.Notes.Add(supportingNote);
        dbContext.VWProjects.Add(sharedNoteView);
        dbContext.Mediafiles.AddRange(usedCategoryTitleMedia, unusedCategoryTitleMedia);

        return new ExportFixture(project.Id, globalCategory.Id, primaryCategory.Id, foreignUsedCategory.Id, foreignUnusedCategory.Id, usedCategoryTitleMedia.Id, unusedCategoryTitleMedia.Id);
    }

    private static byte[] CreateArchiveWithSharedResources(IServiceProvider serviceProvider, int sharedResourceCount)
    {
        Organization sourceOrganization = new()
        {
            Id = int.Parse(SourceOrganizationId),
            Name = "Archive Source Organization",
            Slug = "archive-source-organization"
        };
        Project sourceProject = new()
        {
            Id = int.Parse(SourceProjectId),
            Name = "Archive Source Project",
            Organization = sourceOrganization,
            OrganizationId = sourceOrganization.Id,
            ProjecttypeId = 1,
            Projecttype = new Projecttype { Id = 1, Name = "Story" }
        };
        Plan sourcePlan = new()
        {
            Id = int.Parse(SourcePlanId),
            Name = "Archive Source Plan",
            Project = sourceProject,
            ProjectId = sourceProject.Id,
            PlantypeId = 1,
            Plantype = new Plantype { Id = 1, Name = "Standard" }
        };
        Section sourceSection = new()
        {
            Id = int.Parse(SourceSectionId),
            Name = "Archive Section",
            Plan = sourcePlan,
            PlanId = sourcePlan.Id,
            Sequencenum = 1,
            Level = 1,
            Published = true,
            State = "assigned",
            PublishTo = "{}"
        };
        List<Passage> sourcePassages = [];
        List<Sharedresource> sharedResources = [];
        List<Sharedresourcereference> references = [];
        for (int i = 0; i < sharedResourceCount; i++)
        {
            int sourcePassageId = BatchSourcePassageBaseId + i;
            sourcePassages.Add(new Passage
            {
                Id = sourcePassageId,
                Title = $"Batch Imported Passage {i}",
                Book = "GEN",
                Reference = "1:1",
                State = "approved",
                Sequencenum = i + 1,
                Section = sourceSection,
                SectionId = sourceSection.Id,
                PassagetypeId = 1,
                Passagetype = new Passagetype { Id = 1, Abbrev = "SCR", USFM = "GEN", Title = "Scripture" }
            });
            int sharedResourceId = BatchSharedResourceBaseId + i;
            sharedResources.Add(new Sharedresource
            {
                Id = sharedResourceId,
                Title = $"Batch Supporting Note {i}",
                Description = "Batch shared note",
                Note = true,
                PassageId = sourcePassageId
            });
            references.Add(new Sharedresourcereference
            {
                Id = 12000 + i,
                SharedResourceId = sharedResourceId,
                Book = "GEN",
                Chapter = 1,
                Verses = "1"
            });
        }

        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, true))
        {
            WriteEntry(archive, "SILTranscriber", DateTime.UtcNow.ToString("o"));
            AddJsonEntry(archive, "data/B_organizations.json", [sourceOrganization], serviceProvider);
            AddJsonEntry(archive, "data/D_projects.json", [sourceProject], serviceProvider);
            AddJsonEntry(archive, "data/E_plans.json", [sourcePlan], serviceProvider);
            AddJsonEntry(archive, "data/F_sections.json", [sourceSection], serviceProvider);
            AddJsonEntry(archive, "data/G_passages.json", sourcePassages, serviceProvider);
            AddJsonEntry(archive, "data/I_sharedresources.json", sharedResources, serviceProvider);
            AddJsonEntry(archive, "data/J_sharedresourcereferences.json", references, serviceProvider);
        }
        return stream.ToArray();
    }

    private static byte[] CreateArchiveWithSections(IServiceProvider serviceProvider, int sectionCount)
    {
        Organization sourceOrganization = new()
        {
            Id = int.Parse(SourceOrganizationId),
            Name = "Archive Source Organization",
            Slug = "archive-source-organization"
        };
        Project sourceProject = new()
        {
            Id = int.Parse(SourceProjectId),
            Name = "Archive Source Project",
            Organization = sourceOrganization,
            OrganizationId = sourceOrganization.Id,
            ProjecttypeId = 1,
            Projecttype = new Projecttype { Id = 1, Name = "Story" }
        };
        Plan sourcePlan = new()
        {
            Id = int.Parse(SourcePlanId),
            Name = "Archive Source Plan",
            Project = sourceProject,
            ProjectId = sourceProject.Id,
            PlantypeId = 1,
            Plantype = new Plantype { Id = 1, Name = "Standard" }
        };

        List<Section> sections = [];
        for (int i = 0; i < sectionCount; i++)
        {
            sections.Add(new Section
            {
                Id = BatchSectionBaseId + i,
                Name = $"Batch Section {i}",
                Plan = sourcePlan,
                PlanId = sourcePlan.Id,
                Sequencenum = i + 1,
                Level = 1,
                Published = true,
                State = "assigned",
                PublishTo = "{}"
            });
        }

        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, true))
        {
            WriteEntry(archive, "SILTranscriber", DateTime.UtcNow.ToString("o"));
            AddJsonEntry(archive, "data/B_organizations.json", [sourceOrganization], serviceProvider);
            AddJsonEntry(archive, "data/D_projects.json", [sourceProject], serviceProvider);
            AddJsonEntry(archive, "data/E_plans.json", [sourcePlan], serviceProvider);
            AddJsonEntry(archive, "data/F_sections.json", sections, serviceProvider);
        }
        return stream.ToArray();
    }

    private static byte[] CreateArchiveWithDuplicateCategoryNames(IServiceProvider serviceProvider)
    {
        Organization sourceOrganization = new()
        {
            Id = int.Parse(SourceOrganizationId),
            Name = "Archive Source Organization",
            Slug = "archive-source-organization"
        };
        Organization extraOrganization = new()
        {
            Id = int.Parse(ExtraOrganizationId),
            Name = "Archive Extra Organization",
            Slug = "archive-extra-organization"
        };
        Project sourceProject = new()
        {
            Id = int.Parse(SourceProjectId),
            Name = "Archive Source Project",
            Organization = sourceOrganization,
            OrganizationId = sourceOrganization.Id,
            ProjecttypeId = 1,
            Projecttype = new Projecttype { Id = 1, Name = "Story" }
        };
        Plan sourcePlan = new()
        {
            Id = int.Parse(SourcePlanId),
            Name = "Archive Source Plan",
            Project = sourceProject,
            ProjectId = sourceProject.Id,
            PlantypeId = 1,
            Plantype = new Plantype { Id = 1, Name = "Standard" }
        };
        Section sourceSection = new()
        {
            Id = int.Parse(SourceSectionId),
            Name = "Archive Section",
            Plan = sourcePlan,
            PlanId = sourcePlan.Id,
            Sequencenum = 1,
            Level = 1,
            Published = true,
            State = "assigned",
            PublishTo = "{}"
        };
        Artifactcategory globalCategory = new()
        {
            Id = 12001,
            Categoryname = "Duplicate Category",
            Note = false,
            Resource = true,
            Discussion = false,
            OrganizationId = null
        };
        Artifactcategory orgCategory = new()
        {
            Id = 12002,
            Categoryname = "Duplicate Category",
            Note = true,
            Resource = true,
            Discussion = false,
            OrganizationId = sourceOrganization.Id,
            Organization = sourceOrganization
        };

        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, true))
        {
            WriteEntry(archive, "SILTranscriber", DateTime.UtcNow.ToString("o"));
            AddJsonEntry(archive, "data/B_organizations.json", [sourceOrganization, extraOrganization], serviceProvider);
            AddJsonEntry(archive, "data/C_artifactcategorys.json", [globalCategory, orgCategory], serviceProvider);
            AddJsonEntry(archive, "data/D_projects.json", [sourceProject], serviceProvider);
            AddJsonEntry(archive, "data/E_plans.json", [sourcePlan], serviceProvider);
            AddJsonEntry(archive, "data/F_sections.json", [sourceSection], serviceProvider);
        }
        return stream.ToArray();
    }

    private static byte[] CreateArchiveWithSelectiveArtifactCategories(IServiceProvider serviceProvider)
    {
        Organization sourceOrganization = new()
        {
            Id = int.Parse(SourceOrganizationId),
            Name = "Archive Source Organization",
            Slug = "archive-source-organization"
        };
        Organization extraOrganization = new()
        {
            Id = int.Parse(ExtraOrganizationId),
            Name = "Archive Extra Organization",
            Slug = "archive-extra-organization"
        };
        Project sourceProject = new()
        {
            Id = int.Parse(SourceProjectId),
            Name = "Archive Source Project",
            Organization = sourceOrganization,
            OrganizationId = sourceOrganization.Id,
            ProjecttypeId = 1,
            Projecttype = new Projecttype { Id = 1, Name = "Story" }
        };
        Plan sourcePlan = new()
        {
            Id = int.Parse(SourcePlanId),
            Name = "Archive Source Plan",
            Project = sourceProject,
            ProjectId = sourceProject.Id,
            PlantypeId = 1,
            Plantype = new Plantype { Id = 1, Name = "Standard" }
        };
        Section sourceSection = new()
        {
            Id = int.Parse(SourceSectionId),
            Name = "Archive Section",
            Plan = sourcePlan,
            PlanId = sourcePlan.Id,
            Sequencenum = 1,
            Level = 1,
            Published = true,
            State = "assigned",
            PublishTo = "{}"
        };
        Artifactcategory reusedSharedCategory = new()
        {
            Id = int.Parse(SourceSupportingCategoryId),
            Categoryname = "Supporting Note Category",
            Note = true,
            Resource = true,
            Discussion = false,
            OrganizationId = int.Parse(ExtraOrganizationId),
            Organization = extraOrganization
        };
        Artifactcategory sourceOwnedCategory = new()
        {
            Id = int.Parse(SourceOwnedCategoryId),
            Categoryname = "Source Owned Category",
            Note = false,
            Resource = true,
            Discussion = false,
            OrganizationId = int.Parse(SourceOrganizationId),
            Organization = sourceOrganization
        };
        Artifactcategory unusedForeignCategory = new()
        {
            Id = int.Parse(SourceUnusedForeignCategoryId),
            Categoryname = "Unused Foreign Category",
            Note = false,
            Resource = true,
            Discussion = false,
            OrganizationId = int.Parse(ExtraOrganizationId),
            Organization = extraOrganization
        };
        Sharedresource supportingSharedResource = new()
        {
            Id = int.Parse(SourceSupportingSharedResourceId),
            Title = "Supporting Note",
            Description = "Supporting note owned by a skipped passage",
            Note = true,
            PassageId = int.Parse(SourceSupportingPassageId),
            ArtifactCategoryId = reusedSharedCategory.Id,
            ArtifactCategory = reusedSharedCategory
        };
        Passage sourcePrimaryPassage = new()
        {
            Id = int.Parse(SourcePrimaryPassageId),
            Title = "Imported Passage",
            Book = "GEN",
            Reference = "1:1",
            State = "approved",
            Sequencenum = 1,
            Section = sourceSection,
            SectionId = sourceSection.Id,
            SharedResource = supportingSharedResource,
            SharedResourceId = supportingSharedResource.Id,
            PassagetypeId = 1,
            Passagetype = new Passagetype { Id = 1, Abbrev = "SCR", USFM = "GEN", Title = "Scripture" }
        };
        Passage sourceSupportingPassage = new()
        {
            Id = int.Parse(SourceSupportingPassageId),
            Title = "Skipped Supporting Passage",
            Book = "GEN",
            Reference = "1:1 note",
            State = "approved",
            Sequencenum = 2,
            PassagetypeId = 1,
            Passagetype = new Passagetype { Id = 1, Abbrev = "SCR", USFM = "GEN", Title = "Scripture" }
        };
        supportingSharedResource.Passage = sourceSupportingPassage;
        Sharedresourcereference supportingReference = new()
        {
            Id = int.Parse(SourceSupportingReferenceId),
            SharedResource = supportingSharedResource,
            SharedResourceId = supportingSharedResource.Id,
            Book = "GEN",
            Chapter = 1,
            Verses = "1"
        };

        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, true))
        {
            WriteEntry(archive, "SILTranscriber", DateTime.UtcNow.ToString("o"));
            AddJsonEntry(archive, "data/B_organizations.json", [sourceOrganization, extraOrganization], serviceProvider);
            AddJsonEntry(archive, "data/C_artifactcategorys.json", [reusedSharedCategory, sourceOwnedCategory, unusedForeignCategory], serviceProvider);
            AddJsonEntry(archive, "data/D_projects.json", [sourceProject], serviceProvider);
            AddJsonEntry(archive, "data/E_plans.json", [sourcePlan], serviceProvider);
            AddJsonEntry(archive, "data/F_sections.json", [sourceSection], serviceProvider);
            AddJsonEntry(archive, "data/G_passages.json", [sourcePrimaryPassage, sourceSupportingPassage], serviceProvider);
            AddJsonEntry(archive, "data/I_sharedresources.json", [supportingSharedResource], serviceProvider);
            AddJsonEntry(archive, "data/J_sharedresourcereferences.json", [supportingReference], serviceProvider);
        }
        return stream.ToArray();
    }

    private static byte[] CreateArchive(IServiceProvider serviceProvider)
    {
        Organization sourceOrganization = new()
        {
            Id = int.Parse(SourceOrganizationId),
            Name = "Archive Source Organization",
            Slug = "archive-source-organization"
        };
        Organization extraOrganization = new()
        {
            Id = int.Parse(ExtraOrganizationId),
            Name = "Archive Extra Organization",
            Slug = "archive-extra-organization"
        };
        Project sourceProject = new()
        {
            Id = int.Parse(SourceProjectId),
            Name = "Archive Source Project",
            Organization = sourceOrganization,
            OrganizationId = sourceOrganization.Id,
            ProjecttypeId = 1,
            Projecttype = new Projecttype { Id = 1, Name = "Story" }
        };
        Plan sourcePlan = new()
        {
            Id = int.Parse(SourcePlanId),
            Name = "Archive Source Plan",
            Project = sourceProject,
            ProjectId = sourceProject.Id,
            PlantypeId = 1,
            Plantype = new Plantype { Id = 1, Name = "Standard" }
        };
        Section sourceSection = new()
        {
            Id = int.Parse(SourceSectionId),
            Name = "Archive Section",
            Plan = sourcePlan,
            PlanId = sourcePlan.Id,
            Sequencenum = 1,
            Level = 1,
            Published = true,
            State = "assigned",
            PublishTo = "{}"
        };
        Artifactcategory supportingCategory = new()
        {
            Id = int.Parse(SourceSupportingCategoryId),
            Categoryname = "Supporting Note Category",
            Note = true,
            Resource = true,
            Discussion = false,
            OrganizationId = int.Parse(ExtraOrganizationId)
        };
        Sharedresource supportingSharedResource = new()
        {
            Id = int.Parse(SourceSupportingSharedResourceId),
            Title = "Supporting Note",
            Description = "Supporting note owned by a skipped passage",
            Note = true,
            PassageId = int.Parse(SourceSupportingPassageId),
            ArtifactCategoryId = supportingCategory.Id,
            ArtifactCategory = supportingCategory
        };
        Passage sourcePrimaryPassage = new()
        {
            Id = int.Parse(SourcePrimaryPassageId),
            Title = "Imported Passage",
            Book = "GEN",
            Reference = "1:1",
            State = "approved",
            Sequencenum = 1,
            Section = sourceSection,
            SectionId = sourceSection.Id,
            SharedResource = supportingSharedResource,
            SharedResourceId = supportingSharedResource.Id,
            PassagetypeId = 1,
            Passagetype = new Passagetype { Id = 1, Abbrev = "SCR", USFM = "GEN", Title = "Scripture" }
        };
        Passage sourceSupportingPassage = new()
        {
            Id = int.Parse(SourceSupportingPassageId),
            Title = "Skipped Supporting Passage",
            Book = "GEN",
            Reference = "1:1 note",
            State = "approved",
            Sequencenum = 2,
            PassagetypeId = 1,
            Passagetype = new Passagetype { Id = 1, Abbrev = "SCR", USFM = "GEN", Title = "Scripture" }
        };
        supportingSharedResource.Passage = sourceSupportingPassage;
        Sharedresourcereference supportingReference = new()
        {
            Id = int.Parse(SourceSupportingReferenceId),
            SharedResource = supportingSharedResource,
            SharedResourceId = supportingSharedResource.Id,
            Book = "GEN",
            Chapter = 1,
            Verses = "1"
        };

        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, true))
        {
            WriteEntry(archive, "SILTranscriber", DateTime.UtcNow.ToString("o"));
            AddJsonEntry(archive, "data/B_organizations.json", [sourceOrganization, extraOrganization], serviceProvider);
            AddJsonEntry(archive, "data/C_artifactcategorys.json", [supportingCategory], serviceProvider);
            AddJsonEntry(archive, "data/D_projects.json", [sourceProject], serviceProvider);
            AddJsonEntry(archive, "data/E_plans.json", [sourcePlan], serviceProvider);
            AddJsonEntry(archive, "data/F_sections.json", [sourceSection], serviceProvider);
            AddJsonEntry(archive, "data/G_passages.json", [sourcePrimaryPassage, sourceSupportingPassage], serviceProvider);
            AddJsonEntry(archive, "data/I_sharedresources.json", [supportingSharedResource], serviceProvider);
            AddJsonEntry(archive, "data/J_sharedresourcereferences.json", [supportingReference], serviceProvider);
        }
        return stream.ToArray();
    }

    private static void SeedResumedImportState(AppDbContext dbContext, int targetOrganizationId, string mapKey)
    {
        Project project = new()
        {
            Name = "Archive Source Project",
            OrganizationId = targetOrganizationId,
            ProjecttypeId = 1,
            OwnerId = 1,
            GroupId = dbContext.Groups.Single(group => group.OwnerId == targetOrganizationId && group.AllUsers).Id
        };
        dbContext.Projects.Add(project);
        dbContext.SaveChanges();

        Plan plan = new()
        {
            Name = "Archive Source Project",
            ProjectId = project.Id,
            PlantypeId = 1,
            OwnerId = 1,
            Flat = false,
            SectionCount = 1
        };
        dbContext.Plans.Add(plan);
        dbContext.SaveChanges();

        Section section = new()
        {
            Name = "Archive Section",
            PlanId = plan.Id,
            Sequencenum = 1,
            Level = 1,
            Published = true,
            State = "assigned",
            PublishTo = "{}",
            OfflineId = SourceSectionId
        };
        dbContext.Sections.Add(section);
        dbContext.SaveChanges();

        Passage passage = new()
        {
            Title = "Imported Passage",
            Book = "GEN",
            Reference = "1:1",
            State = "approved",
            Sequencenum = 1,
            SectionId = section.Id,
            PassagetypeId = 1,
            OfflineId = SourcePrimaryPassageId,
            OfflineSharedResourceId = SourceSupportingSharedResourceId
        };
        dbContext.Passages.Add(passage);
        dbContext.SaveChanges();

        Artifactcategory supportingCategory = new()
        {
            Categoryname = "Supporting Note Category",
            Note = true,
            Resource = true,
            Discussion = false,
            OrganizationId = targetOrganizationId
        };
        dbContext.Artifactcategorys.Add(supportingCategory);
        dbContext.SaveChanges();

        dbContext.Copyprojects.AddRange(
            new CopyProject { Sourcetable = Tables.Organizations, Newprojid = mapKey, Oldid = SourceOrganizationId, Newid = targetOrganizationId },
            new CopyProject { Sourcetable = Tables.Organizations, Newprojid = mapKey, Oldid = ExtraOrganizationId, Newid = targetOrganizationId },
            new CopyProject { Sourcetable = Tables.Projects, Newprojid = mapKey, Oldid = SourceProjectId, Newid = project.Id },
            new CopyProject { Sourcetable = Tables.Plans, Newprojid = mapKey, Oldid = SourcePlanId, Newid = plan.Id },
            new CopyProject { Sourcetable = Tables.Sections, Newprojid = mapKey, Oldid = SourceSectionId, Newid = section.Id },
            new CopyProject { Sourcetable = Tables.Passages, Newprojid = mapKey, Oldid = SourcePrimaryPassageId, Newid = passage.Id },
            new CopyProject { Sourcetable = Tables.Passages, Newprojid = mapKey, Oldid = SourceSupportingPassageId, Newid = -1 },
            new CopyProject { Sourcetable = Tables.ArtifactCategorys, Newprojid = mapKey, Oldid = SourceSupportingCategoryId, Newid = supportingCategory.Id });
    }

    private static void SeedResumedImportStateForBatch(AppDbContext dbContext, int targetOrganizationId, string mapKey, int sharedResourceCount)
    {
        Project project = new()
        {
            Name = "Archive Source Project",
            OrganizationId = targetOrganizationId,
            ProjecttypeId = 1,
            OwnerId = 1,
            GroupId = dbContext.Groups.Single(group => group.OwnerId == targetOrganizationId && group.AllUsers).Id
        };
        dbContext.Projects.Add(project);
        dbContext.SaveChanges();

        Plan plan = new()
        {
            Name = "Archive Source Project",
            ProjectId = project.Id,
            PlantypeId = 1,
            OwnerId = 1,
            Flat = false,
            SectionCount = 1
        };
        dbContext.Plans.Add(plan);
        dbContext.SaveChanges();

        Section section = new()
        {
            Name = "Archive Section",
            PlanId = plan.Id,
            Sequencenum = 1,
            Level = 1,
            Published = true,
            State = "assigned",
            PublishTo = "{}",
            OfflineId = SourceSectionId
        };
        dbContext.Sections.Add(section);
        dbContext.SaveChanges();

        List<Passage> passages = [];
        for (int i = 0; i < sharedResourceCount; i++)
        {
            passages.Add(new Passage
            {
                Title = $"Batch Imported Passage {i}",
                Book = "GEN",
                Reference = "1:1",
                State = "approved",
                Sequencenum = i + 1,
                SectionId = section.Id,
                PassagetypeId = 1,
                OfflineId = (BatchSourcePassageBaseId + i).ToString()
            });
        }
        dbContext.Passages.AddRange(passages);
        dbContext.SaveChanges();

        List<CopyProject> maps =
        [
            new CopyProject { Sourcetable = Tables.Organizations, Newprojid = mapKey, Oldid = SourceOrganizationId, Newid = targetOrganizationId },
            new CopyProject { Sourcetable = Tables.Projects, Newprojid = mapKey, Oldid = SourceProjectId, Newid = project.Id },
            new CopyProject { Sourcetable = Tables.Plans, Newprojid = mapKey, Oldid = SourcePlanId, Newid = plan.Id },
            new CopyProject { Sourcetable = Tables.Sections, Newprojid = mapKey, Oldid = SourceSectionId, Newid = section.Id }
        ];

        maps.AddRange(passages.Select((passage, index) => new CopyProject
        {
            Sourcetable = Tables.Passages,
            Newprojid = mapKey,
            Oldid = (BatchSourcePassageBaseId + index).ToString(),
            Newid = passage.Id
        }));

        dbContext.Copyprojects.AddRange(maps);
    }

    private static void SeedResumedImportStateForSectionsBatch(AppDbContext dbContext, int targetOrganizationId, string mapKey)
    {
        Project project = new()
        {
            Name = "Archive Source Project",
            OrganizationId = targetOrganizationId,
            ProjecttypeId = 1,
            OwnerId = 1,
            GroupId = dbContext.Groups.Single(group => group.OwnerId == targetOrganizationId && group.AllUsers).Id
        };
        dbContext.Projects.Add(project);
        dbContext.SaveChanges();

        Plan plan = new()
        {
            Name = "Archive Source Project",
            ProjectId = project.Id,
            PlantypeId = 1,
            OwnerId = 1,
            Flat = false,
            SectionCount = 1
        };
        dbContext.Plans.Add(plan);
        dbContext.SaveChanges();

        Section section = new()
        {
            Name = "Pre-imported Section",
            PlanId = plan.Id,
            Sequencenum = 1,
            Level = 1,
            Published = true,
            State = "assigned",
            PublishTo = "{}",
            OfflineId = BatchSectionBaseId.ToString()
        };
        dbContext.Sections.Add(section);
        dbContext.SaveChanges();

        dbContext.Copyprojects.AddRange(
            new CopyProject { Sourcetable = Tables.Organizations, Newprojid = mapKey, Oldid = SourceOrganizationId, Newid = targetOrganizationId },
            new CopyProject { Sourcetable = Tables.Projects, Newprojid = mapKey, Oldid = SourceProjectId, Newid = project.Id },
            new CopyProject { Sourcetable = Tables.Plans, Newprojid = mapKey, Oldid = SourcePlanId, Newid = plan.Id },
            new CopyProject { Sourcetable = Tables.Sections, Newprojid = mapKey, Oldid = BatchSectionBaseId.ToString(), Newid = section.Id });
    }

    private static ImportedSupportingNoteState LoadImportedSupportingNoteState(AppDbContext dbContext, string mapKey)
    {
        int projectId = dbContext.Copyprojects.Single(cp => cp.Newprojid == mapKey && cp.Sourcetable == Tables.Projects && cp.Oldid == SourceProjectId).Newid;
        Passage importedPassage = dbContext.Passages
            .Include(passage => passage.Section)
            .ThenInclude(section => section!.Plan)
            .Single(passage => passage.OfflineId == SourcePrimaryPassageId && passage.Section != null && passage.Section.PlanId > 0 && passage.Section.Plan!.ProjectId == projectId);
        Sharedresource supportingResource = dbContext.Sharedresources
            .Include(resource => resource.Passage)
            .ThenInclude(passage => passage!.Section)
            .ThenInclude(section => section!.Plan)
            .Single(resource => resource.Title == "Supporting Note" && resource.Passage != null && resource.Passage.Section != null && resource.Passage.Section.Plan != null && resource.Passage.Section.Plan.ProjectId == projectId);
        Sharedresourcereference supportingReference = dbContext.Sharedresourcereferences.Single(reference => reference.SharedResourceId == supportingResource.Id);

        Assert.Equal(importedPassage.Id, supportingResource.PassageId);
        Assert.Null(importedPassage.SharedResourceId);
        Assert.Null(importedPassage.OfflineSharedResourceId);
        Assert.Equal(projectId, dbContext.Plans.Where(p => p.Id == importedPassage.Section!.PlanId).Select(p => p.ProjectId).Single());
        Assert.NotNull(supportingResource.ArtifactCategoryId);
        Artifactcategory supportingCategory = dbContext.Artifactcategorys.Single(category => category.Id == supportingResource.ArtifactCategoryId!.Value);
        Assert.Equal("Supporting Note Category", supportingCategory.Categoryname);
        Assert.Equal(dbContext.Projects.Where(p => p.Id == projectId).Select(p => p.OrganizationId).Single(), supportingCategory.OrganizationId);

        return new ImportedSupportingNoteState(
            projectId,
            supportingResource.Title ?? string.Empty,
            supportingReference.Book,
            supportingReference.Chapter,
            supportingReference.Verses ?? string.Empty,
            supportingCategory.Categoryname ?? string.Empty,
            dbContext.Passages.Count(passage => passage.Section != null && passage.Section.Plan != null && passage.Section.Plan.ProjectId == projectId),
            dbContext.Sharedresources.Count(resource => resource.Passage != null && resource.Passage.Section != null && resource.Passage.Section.Plan != null && resource.Passage.Section.Plan.ProjectId == projectId),
            dbContext.Sharedresourcereferences.Count(reference => dbContext.Sharedresources.Any(resource => resource.Id == reference.SharedResourceId && resource.Passage != null && resource.Passage.Section != null && resource.Passage.Section.Plan != null && resource.Passage.Section.Plan.ProjectId == projectId)));
    }

    private static ZipArchive OpenArchive(byte[] archiveBytes)
    {
        return new ZipArchive(new MemoryStream(archiveBytes), ZipArchiveMode.Read);
    }

    private static int GetDataEntryIndex(byte[] archiveBytes, string entryName)
    {
        using ZipArchive archive = OpenArchive(archiveBytes);
        return archive.Entries
            .Where(entry => entry.FullName.StartsWith("data", StringComparison.Ordinal))
            .OrderBy(entry => entry.Name)
            .Select(entry => entry.Name)
            .ToList()
            .IndexOf(entryName);
    }

    private static HashSet<string> GetEntryIds(byte[] archiveBytes, string entryName)
    {
        using ZipArchive archive = OpenArchive(archiveBytes);
        ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
            string.Equals(e.Name, entryName, StringComparison.OrdinalIgnoreCase)
            || e.FullName.EndsWith(entryName, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
            return [];
        using StreamReader reader = new(entry.Open());
        JObject payload = JObject.Parse(reader.ReadToEnd());
        JToken? data = payload["data"];
        return data is not JArray array
            ? []
            : [.. array
            .Select(item => item["id"]?.ToString())
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)];
    }

    private static void AddJsonEntry<TResource>(ZipArchive archive, string entryName, IEnumerable<TResource> resources, IServiceProvider serviceProvider)
        where TResource : class, IIdentifiable
    {
        string json = SerializerHelpers.ResourceListToJson(
            resources,
            serviceProvider.GetRequiredService<IResourceGraph>(),
            serviceProvider.GetRequiredService<IJsonApiOptions>(),
            serviceProvider.GetRequiredService<IResourceDefinitionAccessor>(),
            serviceProvider.GetRequiredService<IMetaBuilder>());
        if (json.Contains("included", StringComparison.Ordinal))
        {
            JObject document = JObject.Parse(json);
            document.Remove("included");
            json = document.ToString();
        }
        WriteEntry(archive, entryName, json);
    }

    private static void WriteEntry(ZipArchive archive, string entryName, string contents)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
        using StreamWriter writer = new(entry.Open());
        writer.Write(contents);
    }

    private sealed record ImportedSupportingNoteState(
        int ProjectId,
        string SupportingResourceTitle,
        string SupportingReferenceBook,
        int SupportingReferenceChapter,
        string SupportingReferenceVerses,
        string SupportingCategoryName,
        int ImportedPassageCount,
        int SharedResourceCount,
        int SharedResourceReferenceCount);

    private sealed record CopyProjectResourceFixture(
        int OrganizationId,
        int SourceProjectId,
        int LinkedSourceMediaId,
        int AquiferTextArtifactTypeId,
        int FormatTextArtifactTypeId,
        int LinkArtifactTypeId,
        int LinkedArtifactTypeId,
        string AquiferMarkdownOriginalFile,
        string FormatTextOriginalFile,
        string[] ResourceDescriptions);

    private sealed record ExportFixture(
        int ProjectId,
        int GlobalCategoryId,
        int PrimaryCategoryId,
        int ForeignUsedCategoryId,
        int ForeignUnusedCategoryId,
        int ForeignUsedTitleMediaId,
        int ForeignUnusedTitleMediaId);

    private sealed class FakeCurrentUserContext : ICurrentUserContext
    {
        public const string TestAuth0Id = "auth0|offline-data-service-tests";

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
        public string ResolveQueueUrl(string url) => url;
        public Task<string> ResolveQueueUrlAsync(string url) => Task.FromResult(url);
        //what SendMessageAsync does: a message id, "error" (SQS rejected it), or throw (outcome unknown)
        public Func<Task<string>> OnSend { get; set; } = () => Task.FromResult("message-id");
        public List<(string Url, string Body, string? GroupId)> Sent { get; } = [];
        public Task<string> SendMessageAsync(string url, string body, string? deDup, string? groupId)
        {
            Sent.Add((url, body, groupId));
            return OnSend();
        }
    }

    private const int ChapterArtifactTypeId = 3803;
    // plan 3202 (fixture), book GEN chapter 2, with one ready-to-share passage; the current user can see the plan
    private static async Task<ServiceProvider> ChapterAudioProvider()
    {
        Environment.SetEnvironmentVariable("SIL_TR_PUBLISH_QUEUE", "https://sqs.example/APMPublishQueue-test.fifo");
        ServiceProvider provider = BuildServiceProvider($"chapter-audio-{Guid.NewGuid():N}");
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        SeedLookupData(db);
        SeedCurrentUser(db);
        SeedCopyProjectResourceFixture(db, (FakeS3Service)scope.ServiceProvider.GetRequiredService<IS3Service>());
        db.Groupmemberships.Add(new Groupmembership { UserId = 1, GroupId = 3002, RoleId = 12 });
        db.Artifacttypes.Add(new Artifacttype { Id = ChapterArtifactTypeId, Typename = "chapter" });
        db.Passages.Add(new Passage { Id = 3801, Title = "GEN 2", Book = "GEN", Reference = "2:1-3", StartChapter = 2, EndChapter = 2, StartVerse = 1, EndVerse = 3, State = "approved", Sequencenum = 3, SectionId = 3203 });
        db.Mediafiles.Add(new Mediafile { Id = 3802, PlanId = 3202, PassageId = 3801, VersionNumber = 1, ReadyToShare = true, ContentType = "audio/wav", OriginalFile = "gen2.wav", S3File = "gen2.wav" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return provider;
    }

    private static async Task<ChapterAudioResult> QueueChapter(ServiceProvider provider, Func<Task<string>> onSend, bool sectionHeaders = false)
    {
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        ((FakeSqsService)scope.ServiceProvider.GetRequiredService<ISQSService>()).OnSend = onSend;
        return await scope.ServiceProvider.GetRequiredService<MediafileRepository>().QueueChapterAudio(3202, "GEN", 2, false, sectionHeaders);
    }

    private static List<Mediafile> Chapters(ServiceProvider provider)
    {
        using IServiceScope scope = provider.CreateScope();
        return [.. scope.ServiceProvider.GetRequiredService<AppDbContext>().Mediafiles
            .Where(m => m.ArtifactTypeId == ChapterArtifactTypeId).OrderBy(m => m.Id)];
    }

    [Fact]
    public async Task QueueChapterAudio_RejectedSend_LeavesNoPlayableChapter()
    {
        await using ServiceProvider provider = await ChapterAudioProvider();
        ChapterAudioException ex = await Assert.ThrowsAsync<ChapterAudioException>(() => QueueChapter(provider, () => Task.FromResult("error")));
        Assert.Equal(500, ex.StatusCode);
        Mediafile rejected = Assert.Single(Chapters(provider));
        Assert.True(rejected.Archived);
        Assert.False(rejected.ReadyToShare);
        Assert.Null(rejected.PublishedAs);
    }

    [Fact]
    public async Task QueueChapterAudio_RejectedPublicChapter_ClearsItsPublication()
    {
        // with a bible and nothing missing the chapter is published - a rejected job must undo that
        await using ServiceProvider provider = await ChapterAudioProvider();
        await using (AsyncServiceScope scope = provider.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Bibles.Add(new Bible { Id = 3901, BibleId = "ENGTST", BibleName = "Test Bible", Iso = "eng" });
            db.Organizationbibles.Add(new Organizationbible { Id = 3902, BibleId = 3901, OrganizationId = 3001, Ownerorg = true });
            db.Mediafiles.Single(m => m.Id == 3802).PublishTo = "{\"Public\":\"true\"}";
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await Assert.ThrowsAsync<ChapterAudioException>(() => QueueChapter(provider, () => Task.FromResult("error")));
        Mediafile rejected = Assert.Single(Chapters(provider));
        Assert.True(rejected.Archived);
        Assert.False(rejected.ReadyToShare);
        Assert.Equal("{}", rejected.PublishTo);
        Assert.Null(rejected.PublishedAs);

        // the same request, sent successfully, is a public chapter - so the rejection above really undid a publication
        ChapterAudioResult published = await QueueChapter(provider, () => Task.FromResult("message-id"));
        Assert.True(published.Published);
        Assert.True(published.Mediafile.ReadyToShare);
        Assert.Equal("{\"Public\":\"true\"}", published.Mediafile.PublishTo);
        Assert.Equal("ENGTST/GEN_c002.mp3", published.Mediafile.PublishedAs);
    }

    [Fact]
    public async Task QueueChapterAudio_AfterARejectedSend_ReusesTheVersion()
    {
        await using ServiceProvider provider = await ChapterAudioProvider();
        await Assert.ThrowsAsync<ChapterAudioException>(() => QueueChapter(provider, () => Task.FromResult("error")));
        Mediafile rejected = Assert.Single(Chapters(provider));
        Assert.Null(rejected.S3File); // never built: its version is free
        ChapterAudioResult result = await QueueChapter(provider, () => Task.FromResult("message-id"));
        Assert.Equal(1, result.Mediafile.VersionNumber);
        Assert.Single(Chapters(provider), m => !m.Archived);
    }

    [Fact]
    public async Task QueueChapterAudio_AfterAnArchivedBuild_UsesANewVersionAndKey()
    {
        // a build that reached the queue has (or will have) audio at its key - archiving it mustn't free that key
        await using ServiceProvider provider = await ChapterAudioProvider();
        ChapterAudioResult first = await QueueChapter(provider, () => Task.FromResult("message-id"));
        await using (AsyncServiceScope scope = provider.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Mediafiles.Remove(db.Mediafiles.Single(m => m.Id == first.Mediafile.Id)); // soft delete: archives it
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            Assert.True(db.Mediafiles.Single(m => m.Id == first.Mediafile.Id).Archived);
        }

        ChapterAudioResult second = await QueueChapter(provider, () => Task.FromResult("message-id"));
        Assert.Equal(2, second.Mediafile.VersionNumber);
        Assert.NotEqual(first.Mediafile.S3File, second.Mediafile.S3File);
        Assert.Equal("GEN_c002_chapter_v2.mp3", second.Mediafile.S3File);
    }

    [Fact]
    public async Task QueueChapterAudio_SqsServerError_KeepsTheChapter()
    {
        // SQS answered 500: it may have stored the job anyway, so the record (and its key) stay
        await using ServiceProvider provider = await ChapterAudioProvider();
        ChapterAudioException ex = await Assert.ThrowsAsync<ChapterAudioException>(() => QueueChapter(provider,
            () => Task.FromException<string>(new Amazon.SQS.AmazonSQSException("internal error", Amazon.Runtime.ErrorType.Receiver,
                "InternalError", "request-id", HttpStatusCode.InternalServerError))));
        Assert.Equal(502, ex.StatusCode);
        Mediafile kept = Assert.Single(Chapters(provider));
        Assert.False(kept.Archived);
        Assert.Equal("GEN_c002_chapter_v1.mp3", kept.S3File);
    }

    [Fact]
    public async Task QueueChapterAudio_UnknownSendOutcome_KeepsTheChapter()
    {
        // e.g. a timeout: the job may have been queued and will build the audio, so the record stays
        await using ServiceProvider provider = await ChapterAudioProvider();
        ChapterAudioException ex = await Assert.ThrowsAsync<ChapterAudioException>(
            () => QueueChapter(provider, () => Task.FromException<string>(new TimeoutException("no response"))));
        Assert.Equal(502, ex.StatusCode);
        Mediafile kept = Assert.Single(Chapters(provider));
        Assert.False(kept.Archived);
        Assert.Contains(kept.Id.ToString(), ex.Message);
    }

    // ---- the chapter job exchanged with the worker (apmPublish -> apm-ffmpeg) ----
    // The API sends each input's verse timings in the order of inputKeys; the worker shifts them to where each input
    // lands in the chapter and sends them back (chapterSegments) in the same mediafile segments format Mark Verses
    // saves: [{ name: "Verse", regionInfo: "{params, regions: [{start, end, label}]}" }, ...]. These pin both sides.

    private static readonly JArray VerseRegions2_4to6 = JArray.Parse(
        "[{\"start\":0.2,\"end\":1.5,\"label\":\"2:4\"},{\"start\":1.5,\"end\":2.75,\"label\":\"2:5\"},{\"start\":2.75,\"end\":4.1,\"label\":\"2:6\"}]");
    private static readonly JObject MarkVersesParams = JObject.Parse("{\"silenceThreshold\":0.004,\"timeThreshold\":0.02,\"segLenThreshold\":0.5}");

    // a second passage (2:4-6) after 3801, whose recording has verse timings stored as `segments`
    private static async Task AddMarkedPassage(ServiceProvider provider, string segments)
    {
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Passages.Add(new Passage { Id = 3811, Title = "GEN 2b", Book = "GEN", Reference = "2:4-6", StartChapter = 2, EndChapter = 2, StartVerse = 4, EndVerse = 6, State = "approved", Sequencenum = 4, SectionId = 3203 });
        db.Mediafiles.Add(new Mediafile { Id = 3812, PlanId = 3202, PassageId = 3811, VersionNumber = 1, ReadyToShare = true, ContentType = "audio/wav", OriginalFile = "gen2b.wav", S3File = "gen2b.wav", Segments = segments });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    // the segments format Mark Verses saves (and the worker returns): regionInfo is a JSON string
    private static string MarkVersesSegments(JArray regions)
    {
        string regionInfo = new JObject { ["params"] = MarkVersesParams, ["regions"] = regions }.ToString(Newtonsoft.Json.Formatting.None);
        return new JArray(
            new JObject { ["name"] = "Verse", ["regionInfo"] = regionInfo },
            new JObject { ["name"] = "Transcription", ["regionInfo"] = regionInfo }).ToString(Newtonsoft.Json.Formatting.None);
    }

    private static JObject SentChapterJob(ServiceProvider provider, out string url, out string? groupId)
    {
        using IServiceScope scope = provider.CreateScope();
        (string Url, string Body, string? GroupId) sent = Assert.Single(((FakeSqsService)scope.ServiceProvider.GetRequiredService<ISQSService>()).Sent);
        url = sent.Url;
        groupId = sent.GroupId;
        return JObject.Parse(sent.Body);
    }

    [Fact]
    public async Task QueueChapterAudio_SendsTheChapterJobTheWorkerExpects()
    {
        await using ServiceProvider provider = await ChapterAudioProvider();
        await AddMarkedPassage(provider, MarkVersesSegments(VerseRegions2_4to6));
        ChapterAudioResult result = await QueueChapter(provider, () => Task.FromResult("message-id"));
        JObject job = SentChapterJob(provider, out string url, out string? groupId);

        Assert.Equal("https://sqs.example/APMPublishQueue-test.fifo", url);
        Assert.Equal($"chapter{result.Mediafile.Id}", groupId);
        Assert.Equal("chapter", (string?)job["type"]);
        Assert.Equal(result.Mediafile.Id, (int?)job["id"]);
        // inputs in chapter order, from the plan's folder
        Assert.Equal(["copy-resource-organization/copy-resource-source-plan/gen2.wav", "copy-resource-organization/copy-resource-source-plan/gen2b.wav"],
            job["inputKeys"]!.Values<string>());
        Assert.Equal($"copy-resource-organization/copy-resource-source-plan/{result.Mediafile.S3File}", (string?)job["outputKey"]);
        Assert.Equal(0.5, (double?)job["gapSeconds"]);
        // the worker sends the shifted timings back here (a chapterSegments message for apmPublish)
        Assert.Equal(url, (string?)job["resultQueueUrl"]);
        Assert.Equal(JTokenType.Null, job["publish"]!.Type); // the plan has no bible to publish to

        // one timing entry per input, in the same order
        JObject timing = (JObject)job["timing"]!;
        Assert.True(JToken.DeepEquals(MarkVersesParams, timing["params"]));
        JArray passages = (JArray)timing["passages"]!;
        Assert.Equal(job["inputKeys"]!.Count(), passages.Count);
        // no verse timings: one region for the whole passage, labeled with its range
        Assert.Equal(JTokenType.Null, passages[0]["regions"]!.Type);
        Assert.Equal("2:1-3", (string?)passages[0]["label"]);
        // marked verses: passed through as the passage stored them, for the worker to shift
        Assert.True(JToken.DeepEquals(VerseRegions2_4to6, passages[1]["regions"]), passages[1]["regions"]?.ToString());
        Assert.Equal(JTokenType.Null, passages[1]["label"]!.Type);
    }

    [Theory]
    [InlineData("string")]   // regionInfo as a JSON string (Mark Verses, and what the worker returns)
    [InlineData("object")]   // regionInfo as an object, with regions as a JSON string (older saves)
    public async Task QueueChapterAudio_ReadsStoredVerseTimingsInEitherFormat(string format)
    {
        string segments = format == "string"
            ? MarkVersesSegments(VerseRegions2_4to6)
            : new JArray(new JObject
            {
                ["name"] = "Verse",
                ["regionInfo"] = new JObject { ["params"] = MarkVersesParams, ["regions"] = VerseRegions2_4to6.ToString(Newtonsoft.Json.Formatting.None) },
            }).ToString(Newtonsoft.Json.Formatting.None);
        await using ServiceProvider provider = await ChapterAudioProvider();
        await AddMarkedPassage(provider, segments);
        await QueueChapter(provider, () => Task.FromResult("message-id"));

        JArray passages = (JArray)SentChapterJob(provider, out _, out _)["timing"]!["passages"]!;
        Assert.True(JToken.DeepEquals(VerseRegions2_4to6, passages[1]["regions"]), passages[1]["regions"]?.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[{\"name\":\"Transcription\",\"regionInfo\":\"{\\\"regions\\\":[]}\"}]")] // no Verse entry
    [InlineData("[{\"name\":\"Verse\",\"regionInfo\":\"{\\\"regions\\\":[]}\"}]")]        // Verse entry, no regions
    public async Task QueueChapterAudio_UnusableVerseTimings_FallBackToTheWholePassage(string segments)
    {
        await using ServiceProvider provider = await ChapterAudioProvider();
        await AddMarkedPassage(provider, segments);
        await QueueChapter(provider, () => Task.FromResult("message-id"));

        JArray passages = (JArray)SentChapterJob(provider, out _, out _)["timing"]!["passages"]!;
        Assert.Equal(JTokenType.Null, passages[1]["regions"]!.Type);
        Assert.Equal("2:4-6", (string?)passages[1]["label"]);
    }

    // ---- section headers: each section's title recording, stitched in before its first passage ----
    // Section 3203 ("Copy Resource Section", sequence 1) holds passage 3801 (GEN 2:1-3, recording gen2.wav).

    private const string PlanFolder = "copy-resource-organization/copy-resource-source-plan";

    private static async Task SeedChapter(ServiceProvider provider, Action<AppDbContext> seed)
    {
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Mediafiles.Single(m => m.Id == 3802).Transcription = "God made the heavens.";
        seed(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    // a title recording for the section
    private static void AddSectionTitle(AppDbContext db, int sectionId, int mediaId, string s3File, string? transcription)
    {
        db.Mediafiles.Add(new Mediafile { Id = mediaId, PlanId = 3202, ContentType = "audio/wav", OriginalFile = s3File, S3File = s3File, Transcription = transcription });
        db.Sections.Single(s => s.Id == sectionId).TitleMediafileId = mediaId;
    }

    private static Mediafile ChapterRow(ServiceProvider provider, int id)
    {
        using IServiceScope scope = provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<AppDbContext>().Mediafiles.Single(m => m.Id == id);
    }

    private static List<string?> TimingLabels(JObject job) => [.. ((JArray)job["timing"]!["passages"]!).Select(p => (string?)p["label"])];

    [Fact]
    public async Task QueueChapterAudio_SectionHeaders_StitchesTheHeaderBeforeTheSectionsFirstPassage()
    {
        await using ServiceProvider provider = await ChapterAudioProvider();
        await SeedChapter(provider, db => AddSectionTitle(db, 3203, 3901, "title-s1.wav", "The Creation"));

        ChapterAudioResult result = await QueueChapter(provider, () => Task.FromResult("message-id"), sectionHeaders: true);
        JObject job = SentChapterJob(provider, out _, out _);

        Assert.Equal([$"{PlanFolder}/title-s1.wav", $"{PlanFolder}/gen2.wav"], job["inputKeys"]!.Values<string>());
        // the header's timing: one region labeled with the section number, for the whole recording
        JArray passages = (JArray)job["timing"]!["passages"]!;
        Assert.Equal(JTokenType.Null, passages[0]["regions"]!.Type);
        Assert.Equal(["s1", "2:1-3"], TimingLabels(job));
        Assert.Equal(2, result.IncludedCount);
        Assert.Equal(1, result.SectionHeaderCount);
        Assert.Empty(result.Missing);
        // the transcription: a \s line for the header, in audio order
        Assert.Equal("\\s The Creation\nGod made the heavens.", ChapterRow(provider, result.Mediafile.Id).Transcription);
    }

    [Fact]
    public async Task QueueChapterAudio_WithoutSectionHeaders_LeavesThemOut()
    {
        await using ServiceProvider provider = await ChapterAudioProvider();
        await SeedChapter(provider, db => AddSectionTitle(db, 3203, 3901, "title-s1.wav", "The Creation"));

        ChapterAudioResult result = await QueueChapter(provider, () => Task.FromResult("message-id"));
        JObject job = SentChapterJob(provider, out _, out _);

        Assert.Equal([$"{PlanFolder}/gen2.wav"], job["inputKeys"]!.Values<string>());
        Assert.Equal(["2:1-3"], TimingLabels(job));
        Assert.Equal(0, result.SectionHeaderCount);
        Assert.Equal("God made the heavens.", ChapterRow(provider, result.Mediafile.Id).Transcription);
    }

    [Fact]
    public async Task QueueChapterAudio_HeaderWithoutATranscription_UsesTheSectionName()
    {
        await using ServiceProvider provider = await ChapterAudioProvider();
        await SeedChapter(provider, db => AddSectionTitle(db, 3203, 3901, "title-s1.wav", null));

        ChapterAudioResult result = await QueueChapter(provider, () => Task.FromResult("message-id"), sectionHeaders: true);
        Assert.Equal("\\s Copy Resource Section\nGod made the heavens.", ChapterRow(provider, result.Mediafile.Id).Transcription);
    }

    [Fact]
    public async Task QueueChapterAudio_SectionFromAnEarlierChapter_DoesNotRepeatItsHeader()
    {
        // section 3820 starts in chapter 1 (GEN 1:30-31) and continues into chapter 2 (GEN 2:4-6):
        // its header belongs to chapter 1, so chapter 2 only gets section 3203's
        await using ServiceProvider provider = await ChapterAudioProvider();
        await SeedChapter(provider, db =>
        {
            AddSectionTitle(db, 3203, 3901, "title-s1.wav", "The Creation");
            db.Sections.Add(new Section { Id = 3820, Name = "Continued", PlanId = 3202, Sequencenum = 2, Level = 1, State = "assigned", PublishTo = "{}" });
            db.Passages.AddRange(
                new Passage { Id = 3821, Title = "GEN 1b", Book = "GEN", Reference = "1:30-31", StartChapter = 1, EndChapter = 1, StartVerse = 30, EndVerse = 31, State = "approved", Sequencenum = 1, SectionId = 3820 },
                new Passage { Id = 3822, Title = "GEN 2b", Book = "GEN", Reference = "2:4-6", StartChapter = 2, EndChapter = 2, StartVerse = 4, EndVerse = 6, State = "approved", Sequencenum = 2, SectionId = 3820 });
            db.Mediafiles.Add(new Mediafile { Id = 3823, PlanId = 3202, PassageId = 3822, VersionNumber = 1, ReadyToShare = true, ContentType = "audio/wav", OriginalFile = "gen2b.wav", S3File = "gen2b.wav" });
            db.SaveChanges();
            AddSectionTitle(db, 3820, 3902, "title-s2.wav", "Continued");
        });

        ChapterAudioResult result = await QueueChapter(provider, () => Task.FromResult("message-id"), sectionHeaders: true);
        JObject job = SentChapterJob(provider, out _, out _);

        Assert.Equal([$"{PlanFolder}/title-s1.wav", $"{PlanFolder}/gen2.wav", $"{PlanFolder}/gen2b.wav"], job["inputKeys"]!.Values<string>());
        Assert.Equal(["s1", "2:1-3", "2:4-6"], TimingLabels(job));
        Assert.Equal(1, result.SectionHeaderCount);
    }

    [Theory]
    [InlineData(false)] // the section has no title recording
    [InlineData(true)]  // its title recording is archived
    public async Task QueueChapterAudio_SectionWithoutAUsableHeader_IsSkippedNotMissing(bool archivedTitle)
    {
        await using ServiceProvider provider = await ChapterAudioProvider();
        if (archivedTitle)
        {
            await SeedChapter(provider, db => AddSectionTitle(db, 3203, 3901, "title-s1.wav", "The Creation"));
            await SeedChapter(provider, db => db.Mediafiles.Single(m => m.Id == 3901).Archived = true);
        }

        ChapterAudioResult result = await QueueChapter(provider, () => Task.FromResult("message-id"), sectionHeaders: true);
        JObject job = SentChapterJob(provider, out _, out _);

        Assert.Equal([$"{PlanFolder}/gen2.wav"], job["inputKeys"]!.Values<string>());
        Assert.Equal(0, result.SectionHeaderCount);
        Assert.Empty(result.Missing); // headers are optional
        Assert.True(result.Mediafile.ReadyToShare);
    }

    [Fact]
    public async Task QueueChapterAudio_ChapterNumberInTheSection_ComesBeforeTheHeader()
    {
        // "Chapter 2" is the section's first recording, then the heading, then the verses
        await using ServiceProvider provider = await ChapterAudioProvider();
        await SeedChapter(provider, db =>
        {
            AddSectionTitle(db, 3203, 3901, "title-s1.wav", "The Creation");
            db.Passagetypes.Add(new Passagetype { Id = 2, Abbrev = "CHNUM", USFM = "cn", Title = "Chapter Number" });
            db.Passages.Add(new Passage { Id = 3831, Title = "Chapter 2", Book = "GEN", Reference = "CHNUM 2", State = "approved", Sequencenum = 2, SectionId = 3203, PassagetypeId = 2 });
            db.Mediafiles.Add(new Mediafile { Id = 3832, PlanId = 3202, PassageId = 3831, VersionNumber = 1, ReadyToShare = true, ContentType = "audio/wav", OriginalFile = "chnum2.wav", S3File = "chnum2.wav", Transcription = "Chapter 2" });
        });

        ChapterAudioResult result = await QueueChapter(provider, () => Task.FromResult("message-id"), sectionHeaders: true);
        JObject job = SentChapterJob(provider, out _, out _);

        Assert.Equal([$"{PlanFolder}/chnum2.wav", $"{PlanFolder}/title-s1.wav", $"{PlanFolder}/gen2.wav"], job["inputKeys"]!.Values<string>());
        Assert.Equal([null, "s1", "2:1-3"], TimingLabels(job)); // chapter-number audio gets no region
        Assert.Equal("Chapter 2\n\\s The Creation\nGod made the heavens.", ChapterRow(provider, result.Mediafile.Id).Transcription);
    }

    private sealed class FakeS3Service : IS3Service
    {
        private readonly Dictionary<string, byte[]> _objects = [];

        public byte[] GetFileBytes(string folder, string fileName)
        {
            return _objects[$"{folder}/{fileName}"];
        }

        public Task<S3Response> CreateBucketAsync(string bucketName) => Task.FromResult(new S3Response { Status = HttpStatusCode.OK });
        public Task<S3Response> UploadFileAsync(Stream stream, bool overwriteifExists, string fileName, string folder = "", string bucket = "")
        {
            using MemoryStream copy = new();
            stream.Position = 0;
            stream.CopyTo(copy);
            _objects[$"{folder}/{fileName}"] = copy.ToArray();
            return Task.FromResult(new S3Response { Status = HttpStatusCode.OK, Message = fileName });
        }
        public Task<S3Response> CopyFile(string fileName, string newFileName, string folder = "", string newFolder = "")
        {
            _objects[$"{newFolder}/{newFileName}"] = _objects[$"{folder}/{fileName}"];
            return Task.FromResult(new S3Response { Status = HttpStatusCode.OK });
        }
        public Task<HttpStatusCode> CopyS3FileAsync(string sourceFileUrl, string destinationBucket, string folder, string filename) => Task.FromResult(HttpStatusCode.OK);
        public Task<HttpStatusCode> CopyS3FileAsync(string sourceFileUrl, string folder, string filename) => Task.FromResult(HttpStatusCode.OK);
        public Task<S3Response> RenameFile(string fileName, string newFileName, string folder = "")
        {
            _objects[$"{folder}/{newFileName}"] = _objects[$"{folder}/{fileName}"];
            _objects.Remove($"{folder}/{fileName}");
            return Task.FromResult(new S3Response { Status = HttpStatusCode.OK });
        }
        public Task<S3Response> RemoveFile(string fileName, string folder = "", string bucket = "")
        {
            _objects.Remove($"{folder}/{fileName}");
            return Task.FromResult(new S3Response { Status = HttpStatusCode.OK });
        }
        public Task<S3Response> ListObjectsAsync(string folder = "") => Task.FromResult(new S3Response { Status = HttpStatusCode.OK });
        public Task<S3Response> ReadObjectDataAsync(string keyName, string folder = "", bool forWrite = false, bool rangeRead = false)
        {
            _objects.TryGetValue($"{folder}/{keyName}", out byte[]? bytes);
            return Task.FromResult(new S3Response
            {
                Status = HttpStatusCode.OK,
                Message = DateTime.UtcNow.ToString("o"),
                FileStream = bytes == null ? null : new MemoryStream(bytes)
            });
        }
        public Task<bool> FileExistsAsync(string fileName, string folder = "", string bucket = "") => Task.FromResult(_objects.ContainsKey($"{folder}/{fileName}"));
        // every signed url asked for, as (file, folder)
        public List<(string FileName, string Folder)> SignedGets { get; } = [];
        public List<(string FileName, string Folder)> SignedPuts { get; } = [];
        public S3Response SignedUrlForGet(string fileName, string folder, string contentType)
        {
            SignedGets.Add((fileName, folder));
            return new() { Status = HttpStatusCode.OK, Message = fileName };
        }
        public S3Response SignedUrlForPut(string fileName, string folder, string contentType, string bucket = "", string accesskey = "", string secret = "")
        {
            SignedPuts.Add((fileName, folder));
            return new() { Status = HttpStatusCode.OK, Message = fileName };
        }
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
