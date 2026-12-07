using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Services;
using SIL.Transcriber.Services.Contracts;
using SIL.Transcriber.Utility;
using System.IO.Compression;
using System.Net;
using Xunit;

namespace TranscriberAPI.Tests.Services;

//Sync (.itf) import: recording offline ids per plan, failed link downloads, failed publishing,
//shared resource titles, and offline ids matched to an existing row across resumes
public partial class OfflineDataServiceTests
{
    private static List<JObject> ReportEntries(IEnumerable<Fileresponse> calls) =>
        [.. calls.SelectMany(c => JArray.Parse(c.Message)).OfType<JObject>()];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportSync_RecordingOfflineId_IsOnlyLookedUpInTheFilesPlan(bool stopEachRow)
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        //another project's plan already has a recording with the same offline id - online allows that
        db.Projects.Add(new Project { Id = 48, Name = "Other", OrganizationId = 40, GroupId = 41, OwnerId = 1, ProjecttypeId = 1 });
        db.Plans.Add(new Plan { Id = 49, Name = "Other", Slug = "plan-49", ProjectId = 48, OwnerId = 1, PlantypeId = 1 });
        db.Mediafiles.Add(new Mediafile { Id = 70, PlanId = 49, OfflineId = "mf-same", ContentType = "text/plain", Transcription = "other plan", VersionNumber = 1 });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        List<Fileresponse> calls = await ImportSync(provider, ProjectFile(("H_mediafiles", [
            Row("mediafiles", "mf-same", new { originalFile = "n.txt", contentType = "text/plain", transcription = "mine", versionNumber = 1 },
                new() { ["plan"] = "44", ["passage"] = "46" })])), 43, setup: stopEachRow ? NoTime : null, maxCalls: 100);

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        Mediafile other = db.Mediafiles.AsNoTracking().Single(m => m.Id == 70);
        Assert.Equal(49, other.PlanId);
        Assert.Equal("other plan", other.Transcription);
        Mediafile mine = db.Mediafiles.AsNoTracking().Single(m => m.OfflineId == "mf-same" && m.PlanId == 44);
        Assert.Equal("mine", mine.Transcription);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)] //an expired signed url
    [InlineData(HttpStatusCode.NotFound)]
    public async Task RecordingLink_ServerRefuses_IsRefusedWithoutTheLink(HttpStatusCode status)
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext _) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        MediafileService service = scope.ServiceProvider.GetRequiredService<MediafileService>();
        service.LinkHandler = new FakeLinkHandler(_ => new HttpResponseMessage(status));

        LinkNotAllowedException e = await Assert.ThrowsAsync<LinkNotAllowedException>(() =>
            service.FetchS3LinkAsync(Linked("https://faithbridge-media.s3.amazonaws.com/a.mp3?Signature=SECRET")));
        Assert.Contains(((int)status).ToString(), e.Reason);
        Assert.DoesNotContain("SECRET", e.Reason);
    }

    [Fact]
    public async Task RecordingLink_ServerUnreachable_IsRefusedWithoutTheLink()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext _) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        MediafileService service = scope.ServiceProvider.GetRequiredService<MediafileService>();
        service.LinkHandler = new FakeLinkHandler(uri => throw new HttpRequestException($"No such host: {uri}"));

        LinkNotAllowedException e = await Assert.ThrowsAsync<LinkNotAllowedException>(() =>
            service.FetchS3LinkAsync(Linked("https://faithbridge-media.s3.amazonaws.com/a.mp3?Signature=SECRET")));
        Assert.Contains("reached", e.Reason);
        Assert.DoesNotContain("SECRET", e.Reason);
    }

    [Theory]
    [InlineData("{\"Public\": \"true\"}")]                          //published as the section is saved
    [InlineData("{\"Public\": \"true\", \"Propagate\": \"true\"}")]  //published once the rest of the file is in
    public async Task ImportSync_SectionPublishingFails_IsReported(string publishTo)
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        List<Fileresponse> calls = await ImportSync(provider, ProjectFile(("F_sections", [Row("sections", "45", new { publishTo })])), 43,
            setup: service => service.CheckSectionPublish = (section, before) => throw new InvalidOperationException("queue down"));

        //the section's change is in - and the client is told it wasn't published
        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        Assert.Equal(publishTo, db.Sections.AsNoTracking().Single(s => s.Id == 45).PublishTo);
        JObject failed = Assert.Single(ReportEntries(calls), r => r["failed"] != null);
        Assert.Equal("sections", (string?)failed["type"]);
        Assert.Equal("45", (string?)failed["id"]);
        Assert.Contains("published", (string?)failed["failed"]);
    }

    [Fact]
    public async Task ImportSync_SharedResourceChanged_PublishesItsTitleAsOnline()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Sharedresources.Add(new Sharedresource { Id = 80, PassageId = 46, Title = "Old" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        List<(int Id, int? Title)> published = [];

        //its new title recording was made offline
        List<Fileresponse> calls = await ImportSync(provider, ProjectFile(
            ("H_mediafiles", [Row("mediafiles", "mf-t", new { originalFile = "t.txt", contentType = "text/plain", versionNumber = 1 },
                new() { ["plan"] = "44" })]),
            ("I_sharedresources", [Row("sharedresources", "80", new { title = "New" }, new() { ["title-mediafile"] = "mf-t" })])), 43,
            setup: service => service.PublishSharedResourceTitle = sr => { published.Add((sr.Id, sr.TitleMediafileId)); return Task.CompletedTask; });

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        int title = db.Mediafiles.AsNoTracking().Single(m => m.OfflineId == "mf-t").Id;
        Assert.Equal([(80, title)], published);
        Assert.Equal("New", db.Sharedresources.AsNoTracking().Single(s => s.Id == 80).Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportSync_TwoOfflineCategoriesMatchingOneTheTeamHas_AreBothFoundAfterAResume(bool stopEachRow)
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Artifactcategorys.Add(new Artifactcategory { Id = 60, OrganizationId = 40, Categoryname = "Notes" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        string categoryType = provider.GetRequiredService<JsonApiDotNetCore.Configuration.IResourceGraph>()
            .GetResourceType<Artifactcategory>().PublicName;

        List<Fileresponse> calls = await ImportSync(provider, ProjectFile(
            ("C_artifactcategorys", [
                Row(categoryType, "ac-a", new { categoryname = "Notes" }, new() { ["organization"] = "40" }),
                Row(categoryType, "ac-b", new { categoryname = "Notes" }, new() { ["organization"] = "40" })]),
            ("H_mediafiles", [
                Row("mediafiles", "mf-a", new { originalFile = "a.txt", contentType = "text/plain", versionNumber = 1 },
                    new() { ["plan"] = "44", ["artifact-category"] = "ac-a" }),
                Row("mediafiles", "mf-b", new { originalFile = "b.txt", contentType = "text/plain", versionNumber = 1 },
                    new() { ["plan"] = "44", ["artifact-category"] = "ac-b" })])), 43, setup: stopEachRow ? NoTime : null, maxCalls: 100);

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        Assert.Single(db.Artifactcategorys.AsNoTracking());
        Assert.Equal(60, db.Mediafiles.AsNoTracking().Single(m => m.OfflineId == "mf-a").ArtifactCategoryId);
        Assert.Equal(60, db.Mediafiles.AsNoTracking().Single(m => m.OfflineId == "mf-b").ArtifactCategoryId);
        //kept only while the upload is imported
        Assert.Empty(db.Copyprojects.AsNoTracking().Where(c => c.Newprojid.StartsWith("itf:")));
    }

    [Fact]
    public async Task ImportSync_ItfsBundle_FileThatFailsPartWay_IsReportedWhenTheBundleIsDone()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        //the first file gets past the checks made before anything goes in, then fails on its broken sections
        byte[] broken = SyncFile(("B_organizations", [Row("organizations", "org-a", new { name = "A" }, new() { ["owner"] = "1" })]));
        using (MemoryStream stream = new())
        {
            stream.Write(broken);
            using (ZipArchive zip = new(stream, ZipArchiveMode.Update, true))
            using (StreamWriter writer = new(zip.CreateEntry("data/F_sections.json").Open()))
                writer.Write("{ not json");
            broken = stream.ToArray();
        }
        //the second takes a call per row - the bundle's response for the first file is a resume
        byte[] good = SyncFile(("B_organizations", [
            Row("organizations", "org-b", new { name = "B" }, new() { ["owner"] = "1" }),
            Row("organizations", "org-c", new { name = "C" }, new() { ["owner"] = "1" })]));
        using MemoryStream bundle = new();
        using (ZipArchive zip = new(bundle, ZipArchiveMode.Create, true))
            foreach ((string name, byte[] bytes) in new[] { ("broken.itf", broken), ("good.itf", good) })
            {
                using Stream entry = zip.CreateEntry(name).Open();
                entry.Write(bytes);
            }
        FakeS3Service s3 = (FakeS3Service)provider.GetRequiredService<IS3Service>();
        await s3.UploadFileAsync(new MemoryStream(bundle.ToArray()), true, "broken.itfs", "imports");

        List<Fileresponse> calls = [];
        int fileIndex = 0, start = 0;
        do
        {
            await using AsyncServiceScope call = provider.CreateAsyncScope();
            OfflineDataService service = (OfflineDataService)call.ServiceProvider.GetRequiredService<IOfflineDataService>();
            NoTime(service);
            calls.Add(await service.ImportSyncFileAsync("broken.itfs", fileIndex, start));
            if (calls[^1].Status != HttpStatusCode.PartialContent)
                break;
            string[] next = calls[^1].Startindex.Split('/');
            fileIndex = int.Parse(next[0]);
            start = int.Parse(next[1]);
        } while (calls.Count < 100);

        Assert.True(calls.Count > 2, "the good file should take several calls");
        Assert.Equal(HttpStatusCode.PartialContent, calls[0].Status);
        //the good file is in, and the broken one is reported once the bundle is done
        Assert.Equal(["B", "C"], db.Organizations.AsNoTracking().Where(o => o.Name == "B" || o.Name == "C").Select(o => o.Name).Order().ToList());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, calls[^1].Status);
        Assert.Contains("broken.itf", calls[^1].Message);
        //reported once, though it was found on the first call and the bundle took several more
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(calls[^1].Message, "\"broken[.]itf\""));
        //kept only while the bundle is imported
        Assert.False(await s3.FileExistsAsync("broken.itfs.errors.json", "imports"));
    }
}
