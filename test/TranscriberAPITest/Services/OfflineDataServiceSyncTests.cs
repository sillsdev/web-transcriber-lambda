using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

//Sync (.itf) import: changes made while the client couldn't reach the server, in any table
public partial class OfflineDataServiceTests
{
    private static readonly DateTime LastSync = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static JObject Row(string type, string id, object? attributes = null, Dictionary<string, string?>? links = null)
    {
        JObject row = new() { ["type"] = type, ["id"] = id, ["attributes"] = attributes == null ? new JObject() : JObject.FromObject(attributes) };
        if (links != null)
        {
            JObject rels = [];
            foreach ((string name, string? target) in links)
                rels[name] = new JObject { ["data"] = target == null ? JValue.CreateNull() : new JObject { ["type"] = name, ["id"] = target } };
            row["relationships"] = rels;
        }
        return row;
    }

    //an .itf: the date the client last synced, and its changed rows by table
    private static byte[] SyncFile(params (string Entry, JObject[] Rows)[] tables)
    {
        using MemoryStream stream = new();
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create, true))
        {
            WriteEntry(zip, "SILTranscriber", LastSync.ToString("o"));
            WriteEntry(zip, "SILTranscriberOffline", "1");
            WriteEntry(zip, "Version", "1");
            foreach ((string entry, JObject[] rows) in tables)
                WriteEntry(zip, $"data/{entry}.json", new JObject { ["data"] = new JArray(rows) }.ToString());
        }
        return stream.ToArray();
    }

    private static async Task<List<Fileresponse>> ImportSync(IServiceProvider provider, byte[] file, int projectId = 0,
        List<Invitation>? emailed = null, Action<OfflineDataService>? setup = null, int maxCalls = 20)
    {
        FakeS3Service s3 = (FakeS3Service)provider.GetRequiredService<IS3Service>();
        string name = $"sync-{Guid.NewGuid():N}.itf";
        await s3.UploadFileAsync(new MemoryStream(file), true, name, "imports");
        //every call is a request from a client, as in the app (a test may already be one). Set here, not in an
        //async helper this calls: the request is carried by the async flow, and a helper's setting ends with it
        IHttpContextAccessor http = provider.GetRequiredService<IHttpContextAccessor>();
        if (http.HttpContext == null)
        {
            http.HttpContext = new DefaultHttpContext();
            http.HttpContext.Request.Headers["x-fp"] = "test-client";
        }
        List<Fileresponse> responses = [];
        int start = 0;
        for (int call = 0; call < maxCalls; call++)
        {
            //a fresh scope per call, like a new request
            await using AsyncServiceScope scope = provider.CreateAsyncScope();
            IOfflineDataService service = scope.ServiceProvider.GetRequiredService<IOfflineDataService>();
            //never send real mail
            ((OfflineDataService)service).SendInvitationEmail = inv =>
            {
                emailed?.Add(inv);
                return Task.CompletedTask;
            };
            //never queue real publishing
            ((OfflineDataService)service).CheckSectionPublish = (section, before) => Task.FromResult(false);
            ((OfflineDataService)service).PublishBibleTitles = bible => Task.CompletedTask;
            ((OfflineDataService)service).PublishTitle = mediafileId => Task.CompletedTask;
            ((OfflineDataService)service).PublishSharedResourceTitle = sr => Task.CompletedTask;
            setup?.Invoke((OfflineDataService)service);
            Fileresponse fr = await service.ImportSyncFileAsync(projectId, name, start);
            responses.Add(fr);
            if (fr.Status != HttpStatusCode.PartialContent)
                break;
            start = int.Parse(fr.Startindex);
        }
        return responses;
    }

    private static async Task<(ServiceProvider Provider, AsyncServiceScope Scope, AppDbContext Db)> SyncProvider(SlugTrigger? slugTrigger = null)
    {
        ServiceProvider provider = BuildServiceProvider($"sync-{Guid.NewGuid():N}", slugTrigger);
        AsyncServiceScope scope = provider.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        SeedLookupData(db);
        SeedCurrentUser(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (provider, scope, db);
    }

    //everything a client makes for a new team and project, linked by its own ids
    private static byte[] NewOrgAndProjectFile() => SyncFile(
        ("B_organizations", [Row("organizations", "org-x", new { name = "Offline Team" }, new() { ["owner"] = "1" })]),
        ("C_groups", [Row("groups", "grp-x", new { name = "All users", abbreviation = "all-users", allUsers = true }, new() { ["owner"] = "org-x" })]),
        ("C_organizationmemberships", [Row("organizationmemberships", "om-x", null, new() { ["organization"] = "org-x", ["user"] = "1", ["role"] = "2" })]),
        ("D_groupmemberships", [Row("groupmemberships", "gm-x", null, new() { ["group"] = "grp-x", ["user"] = "1", ["role"] = "11" })]),
        ("D_projects", [Row("projects", "proj-x", new { name = "Offline Project" },
            new() { ["organization"] = "org-x", ["group"] = "grp-x", ["projecttype"] = "1", ["owner"] = "1" })]),
        ("E_plans", [Row("plans", "plan-x", new { name = "Offline Project" }, new() { ["project"] = "proj-x", ["plantype"] = "1" })]),
        //the section's title recording comes later in the file
        ("F_sections", [Row("sections", "sec-x", new { name = "Creation", sequencenum = 1, level = 3 },
            new() { ["plan"] = "plan-x", ["title-mediafile"] = "mf-title" })]),
        ("G_passages", [Row("passages", "psg-x", new { sequencenum = 1, book = "GEN", reference = "1:1-5" }, new() { ["section"] = "sec-x" })]),
        ("H_mediafiles", [Row("mediafiles", "mf-title", new { originalFile = "title.mp3", s3file = "title.mp3", contentType = "audio/mpeg", artifactTypeId = (int?)null },
            new() { ["plan"] = "plan-x", ["passage"] = "psg-x" })]));

    [Fact]
    public async Task ImportSync_CreatesANewOrgAndProjectLinkedByOfflineIds()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;

        List<Fileresponse> responses = await ImportSync(provider, NewOrgAndProjectFile());

        Assert.Equal(HttpStatusCode.OK, responses[^1].Status);
        Organization org = db.Organizations.Single(o => o.OfflineId == "org-x");
        Assert.Equal("Offline Team", org.Name);
        Assert.Equal(1, org.OwnerId);
        Group group = db.Groups.Single(g => g.OfflineId == "grp-x");
        Assert.Equal(org.Id, group.OwnerId);
        Assert.Single(db.Organizationmemberships.Where(m => m.OrganizationId == org.Id && m.UserId == 1));
        Assert.Single(db.Groupmemberships.Where(m => m.GroupId == group.Id && m.UserId == 1));
        Project project = db.Projects.Single(p => p.OfflineId == "proj-x");
        Assert.Equal(org.Id, project.OrganizationId);
        Assert.Equal(group.Id, project.GroupId);
        Plan plan = db.Plans.Single(p => p.OfflineId == "plan-x");
        Assert.Equal(project.Id, plan.ProjectId);
        Section section = db.Sections.Single(s => s.OfflineId == "sec-x");
        Assert.Equal(plan.Id, section.PlanId);
        Passage passage = db.Passages.Single(p => p.OfflineId == "psg-x");
        Assert.Equal(section.Id, passage.SectionId);
        Mediafile title = db.Mediafiles.Single(m => m.OfflineId == "mf-title");
        Assert.Equal(plan.Id, title.PlanId);
        Assert.Equal(passage.Id, title.PassageId);
        //a link to a row later in the file is filled in by the second pass
        Assert.Equal(title.Id, section.TitleMediafileId);
    }

    [Fact]
    public async Task ImportSync_SameFileTwice_AddsNothingTheSecondTime()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        byte[] file = NewOrgAndProjectFile();

        await ImportSync(provider, file);
        List<Fileresponse> again = await ImportSync(provider, file);

        Assert.Equal(HttpStatusCode.OK, again[^1].Status);
        Assert.Single(db.Organizations.Where(o => o.OfflineId == "org-x"));
        Assert.Single(db.Projects.Where(p => p.OfflineId == "proj-x"));
        Assert.Single(db.Sections.Where(s => s.OfflineId == "sec-x"));
        Assert.Single(db.Passages.Where(p => p.OfflineId == "psg-x"));
        Assert.Single(db.Mediafiles.Where(m => m.OfflineId == "mf-title"));
        Assert.Single(db.Groupmemberships);
    }

    private static void SeedSyncProject(AppDbContext db)
    {
        db.Organizations.Add(new Organization { Id = 40, Name = "Org", OwnerId = 1, Slug = "org-40" });
        db.Groups.Add(new Group { Id = 41, Name = "All users", Abbreviation = "all-users", AllUsers = true, OwnerId = 40 });
        db.Groupmemberships.Add(new Groupmembership { Id = 42, GroupId = 41, UserId = 1, RoleId = 11 });
        db.Projects.Add(new Project { Id = 43, Name = "Project", OrganizationId = 40, GroupId = 41, OwnerId = 1, ProjecttypeId = 1 });
        db.Plans.Add(new Plan { Id = 44, Name = "Plan", Slug = "plan-44", ProjectId = 43, OwnerId = 1, PlantypeId = 1 });
        db.Sections.Add(new Section { Id = 45, Name = "Old name", Sequencenum = 1, Level = 3, PlanId = 44, State = "online", TranscriberId = 1 });
        db.Passages.Add(new Passage { Id = 46, SectionId = 45, Sequencenum = 1, Book = "GEN", Reference = "1:1" });
        db.Passages.Add(new Passage { Id = 47, SectionId = 45, Sequencenum = 2, Book = "GEN", Reference = "1:2" });
    }

    private static async Task SetSectionUpdated(AppDbContext db, DateTime when)
    {
        //SaveChanges stamps DateUpdated, so set it afterwards
        Section section = db.Sections.Single(s => s.Id == 45);
        section.DateUpdated = when;
        await db.SaveChangesNoTimestampAsync(TestContext.Current.CancellationToken);
    }

    private static byte[] ProjectFile(params (string Entry, JObject[] Rows)[] tables) =>
        SyncFile([("D_projects", [Row("projects", "43", new { name = "Project" }, new() { ["organization"] = "40" })]), .. tables]);

    [Fact]
    public async Task ImportSync_UpdatesAnyFieldAndKeepsFieldsNotInTheFile()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await SetSectionUpdated(db, LastSync.AddDays(-1));

        //the old sync only took the editor, transcriber and state of a section
        List<Fileresponse> responses = await ImportSync(provider, ProjectFile(
            ("F_sections", [Row("sections", "45", new { name = "New name", sequencenum = 2.5 })])), 43);

        Assert.Equal(HttpStatusCode.OK, responses[^1].Status);
        Section section = db.Sections.AsNoTracking().Single(s => s.Id == 45);
        Assert.Equal("New name", section.Name);
        Assert.Equal(2.5m, section.Sequencenum);
        Assert.Equal("online", section.State); //not in the file: kept
        Assert.Equal(1, section.TranscriberId);
        Assert.Equal("electron", section.LastModifiedOrigin);
        Assert.Equal("[]", responses[^1].Message); //not changed online since the last sync
    }

    [Fact]
    public async Task ImportSync_ChangedOnlineSinceLastSync_ClientWinsAndItIsReported()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await SetSectionUpdated(db, LastSync.AddDays(1));

        List<Fileresponse> responses = await ImportSync(provider, ProjectFile(
            ("F_sections", [Row("sections", "45", new { name = "Offline name" })])), 43);

        Assert.Equal("Offline name", db.Sections.AsNoTracking().Single(s => s.Id == 45).Name);
        JArray report = JArray.Parse(responses[^1].Message);
        JObject change = (JObject)Assert.Single(report);
        Assert.Equal("section", (string?)change["type"]);
        Assert.Equal("Old name", (string?)change["online"]!["data"]!["attributes"]!["name"]);
        Assert.Equal("Offline name", (string?)change["imported"]!["data"]!["attributes"]!["name"]);
    }

    [Fact]
    public async Task ImportSync_ArchivedFlag_DeletesTheRowAndANullLinkClearsIt()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await ImportSync(provider, ProjectFile(
            ("F_sections", [Row("sections", "45", null, new() { ["transcriber"] = null })]),
            ("G_passages", [Row("passages", "47", new { archived = true })])), 43);

        Assert.Null(db.Sections.AsNoTracking().Single(s => s.Id == 45).TranscriberId);
        Assert.True(db.Passages.AsNoTracking().Single(p => p.Id == 47).Archived);
        Assert.False(db.Passages.AsNoTracking().Single(p => p.Id == 46).Archived);
    }

    [Fact]
    public async Task ImportSync_NewMembershipAlreadyOnline_IsNotAddedAgain()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await ImportSync(provider, ProjectFile(
            ("D_groupmemberships", [Row("groupmemberships", "gm-offline", new { fontSize = "large" }, new() { ["group"] = "41", ["user"] = "1", ["role"] = "11" })])), 43);

        Groupmembership membership = Assert.Single(db.Groupmemberships.AsNoTracking());
        Assert.Equal(42, membership.Id);
        Assert.Equal("large", membership.FontSize);
    }

    [Fact]
    public async Task ImportSync_ReferenceTables_AreNeverWritten()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await ImportSync(provider, ProjectFile(
            ("B_roles", [Row("roles", "2", new { rolename = 3 }), Row("roles", "role-new", new { rolename = 3 })])), 43);

        Assert.Equal(4, db.Roles.Count());
        Assert.Equal(RoleName.Admin, db.Roles.AsNoTracking().Single(r => r.Id == 2).Rolename);
    }

    [Fact]
    public async Task ImportSync_ChangedStep_KeepsOnlyTheClientsStateChange()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        //as online: the client sends the step change and its own state change row - nothing else is added
        await ImportSync(provider, ProjectFile(
            ("G_passages", [Row("passages", "46", new { stepComplete = "{\"completed\":[]}", title = "In the beginning" })]),
            ("H_passagestatechanges", [Row("passagestatechanges", "psc-x", new { state = "transcribe", comments = "done" },
                new() { ["passage"] = "46" })])), 43);

        Passage passage = db.Passages.AsNoTracking().Single(p => p.Id == 46);
        Assert.Equal("{\"completed\":[]}", passage.StepComplete);
        Assert.Equal("In the beginning", passage.Title);
        Passagestatechange psc = Assert.Single(db.Passagestatechanges.Where(p => p.PassageId == 46));
        Assert.Equal("psc-x", psc.OfflineId);
    }

    private static void SeedInviteOrg(AppDbContext db, string email)
    {
        db.Organizations.Add(new Organization { Id = 50, Name = "Inviting Org", OwnerId = 1, Slug = "org-50" });
        db.Groups.Add(new Group { Id = 51, Name = "All users", Abbreviation = "all-users", AllUsers = true, OwnerId = 50 });
        db.Groups.Add(new Group { Id = 52, Name = "Team", Abbreviation = "team", OwnerId = 50 });
        db.Invitations.Add(new Invitation
        {
            Id = 53, Email = email, OrganizationId = 50, RoleId = 5, AllUsersRoleId = 12, GroupId = 52, GroupRoleId = 11,
            InvitedBy = "Admin", LoginLink = "https://app"
        });
    }

    [Fact]
    public async Task ImportSync_InvitationMadeOffline_IsAddedAndEmailedOnce()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        byte[] file = ProjectFile(("C_invitations", [Row("invitations", "inv-x",
            new { email = "new@example.com", roleId = 5, allUsersRoleId = 12, invitedBy = "Test User", loginLink = "https://app",
                strings = "{\"Subject\": \"Join us\"}" },
            new() { ["organization"] = "40" })]));
        List<Invitation> emailed = [];

        List<Fileresponse> responses = await ImportSync(provider, file, 43, emailed);
        await ImportSync(provider, file, 43, emailed); //sent again: not emailed again

        Assert.Equal(HttpStatusCode.OK, responses[^1].Status);
        Invitation invite = db.Invitations.Single(i => i.OfflineId == "inv-x");
        Assert.Equal(40, invite.OrganizationId);
        Invitation sent = Assert.Single(emailed);
        Assert.Equal(invite.Id, sent.Id); //saved first: the id is in the email's link
        Assert.Equal("new@example.com", sent.Email);
        Assert.Equal("Org", sent.Organization.Name);
        Assert.Contains("Join us", sent.Strings);
    }

    [Fact]
    public async Task ImportSync_InvitationAcceptedOffline_JoinsTheOrgAndGroup()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedInviteOrg(db, "TEST@example.com"); //the current user
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        List<Fileresponse> responses = await ImportSync(provider, SyncFile(
            ("C_invitations", [Row("invitations", "53", new { accepted = true })])));

        Assert.Equal(HttpStatusCode.OK, responses[^1].Status);
        Assert.True(db.Invitations.AsNoTracking().Single(i => i.Id == 53).Accepted);
        Organizationmembership om = db.Organizationmemberships.Single(m => m.OrganizationId == 50 && m.UserId == 1);
        Assert.Equal(5, om.RoleId);
        Assert.Equal(12, db.Groupmemberships.Single(m => m.GroupId == 51 && m.UserId == 1).RoleId);
        Assert.Equal(11, db.Groupmemberships.Single(m => m.GroupId == 52 && m.UserId == 1).RoleId);
    }

    [Fact]
    public async Task ImportSync_SomeoneElsesInvitation_IsNotChangedButCanBeDeleted()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedInviteOrg(db, "other@example.com");
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await ImportSync(provider, SyncFile(("C_invitations", [Row("invitations", "53", new { accepted = true })])));

        Assert.False(db.Invitations.AsNoTracking().Single(i => i.Id == 53).Accepted);
        Assert.Empty(db.Organizationmemberships.Where(m => m.OrganizationId == 50));

        //the inviter takes it back
        await ImportSync(provider, SyncFile(("C_invitations", [Row("invitations", "53", new { archived = true })])));

        Assert.Empty(db.Invitations.AsNoTracking().Where(i => i.Id == 53));
    }

    //what the online section save is given: the section as saved, and its PublishTo before
    private sealed record PublishCheck(int Id, string? PublishTo, string? PublishToBefore, int? TitleMediafileId);

    private static Action<OfflineDataService> RecordPublishing(List<PublishCheck> sections, List<int>? bibles = null) => service =>
    {
        service.CheckSectionPublish = (section, before) =>
        {
            sections.Add(new PublishCheck(section.Id, section.PublishTo, before.PublishTo, section.TitleMediafileId));
            //as online: once the passages are published Propagate is taken out
            bool propagate = section.PublishTo?.Contains(PublishDestinations.Keys.Propagate) ?? false;
            if (propagate)
                section.PublishTo = PublishDestinations.Public;
            return Task.FromResult(propagate);
        };
        service.PublishBibleTitles = bible =>
        {
            bibles?.Add(bible.Id);
            return Task.CompletedTask;
        };
    };

    [Fact]
    public async Task ImportSync_SectionPublishedOffline_IsPublishedAsOnline()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        List<PublishCheck> checks = [];

        await ImportSync(provider, ProjectFile(("F_sections", [Row("sections", "45",
            new { publishTo = "{\"Public\": \"true\", \"Propagate\": \"true\"}" })])), 43, setup: RecordPublishing(checks));

        PublishCheck check = Assert.Single(checks);
        Assert.Equal(45, check.Id);
        Assert.Contains(PublishDestinations.Keys.Propagate, check.PublishTo);
        Assert.Equal(PublishDestinations.None, check.PublishToBefore); //so it sees PublishTo changed
        Assert.Equal(PublishDestinations.Public, db.Sections.AsNoTracking().Single(x => x.Id == 45).PublishTo);
    }

    [Fact]
    public async Task ImportSync_NewSection_PublishesItsTitleOnceTheTitleIsLinked()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        List<PublishCheck> checks = [];

        await ImportSync(provider, NewOrgAndProjectFile(), setup: RecordPublishing(checks));

        Section section = db.Sections.Single(x => x.OfflineId == "sec-x");
        Assert.Equal(2, checks.Count); //added, then its title linked by the second pass
        Assert.All(checks, c => Assert.Equal(section.Id, c.Id));
        Assert.Null(checks[0].TitleMediafileId);
        Assert.Equal(section.TitleMediafileId, checks[1].TitleMediafileId);
    }

    [Fact]
    public async Task ImportSync_DeletedSection_PublishesNothing()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        List<PublishCheck> checks = [];

        await ImportSync(provider, ProjectFile(("F_sections", [Row("sections", "45", new { archived = true })])), 43,
            setup: RecordPublishing(checks));

        Assert.True(db.Sections.AsNoTracking().Single(x => x.Id == 45).Archived);
        Assert.Empty(checks);
    }

    [Fact]
    public async Task ImportSync_BibleAddedOrChangedOffline_PublishesItsTitles()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        List<PublishCheck> sections = [];
        List<int> bibles = [];

        await ImportSync(provider, SyncFile(("B_bibles", [Row("bibles", "bible-x",
            new { bibleId = "ENGKJV", iso = "eng", bibleName = "King James" })])), setup: RecordPublishing(sections, bibles));
        int id = db.Bibles.Single(x => x.OfflineId == "bible-x").Id;
        await ImportSync(provider, SyncFile(("B_bibles", [Row("bibles", id.ToString(), new { bibleName = "KJV" })])),
            setup: RecordPublishing(sections, bibles));

        Assert.Equal([id, id], bibles);
        Assert.Equal("KJV", db.Bibles.AsNoTracking().Single(x => x.Id == id).BibleName);
    }

    [Fact]
    public async Task ImportSync_ProjectIntegration_IsAddedThenItsSettingsChanged()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Integrations.Add(new Integration { Id = 60, Name = "paratext" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        List<Fileresponse> responses = await ImportSync(provider, ProjectFile(("E_projectintegrations", [Row("projectintegrations", "pi-x",
            new { settings = "{\"ParatextId\": \"abc\"}" }, new() { ["project"] = "43", ["integration"] = "60" })])), 43);

        Assert.Equal(HttpStatusCode.OK, responses[^1].Status);
        Projectintegration pi = db.Projectintegrations.AsNoTracking().Single(x => x.OfflineId == "pi-x");
        Assert.Equal(43, pi.ProjectId);
        Assert.Equal(60, pi.IntegrationId);

        await ImportSync(provider, ProjectFile(("E_projectintegrations", [Row("projectintegrations", pi.Id.ToString(),
            new { settings = "{\"ParatextId\": \"def\"}" })])), 43);

        Assert.Contains("def", db.Projectintegrations.AsNoTracking().Single(x => x.Id == pi.Id).Settings);
        Assert.Single(db.Projectintegrations);
    }

    //an image as the client sends it: inline, base64
    private static string GraphicInfo(string name) =>
        new JObject { ["512"] = new JObject { ["name"] = name, ["content"] = "data:image/png;base64,AAECAw==" } }.ToString();

    [Fact]
    public async Task ImportSync_GraphicForASectionMadeOffline_UploadsItsImageAndFindsTheSection()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        byte[] project = NewOrgAndProjectFile();
        //the same file with the section's graphic - its resource-id is the section's offline id
        using MemoryStream stream = new();
        stream.Write(project);
        using (ZipArchive zip = new(stream, ZipArchiveMode.Update, true))
            WriteEntry(zip, "data/I_graphics.json", new JObject { ["data"] = new JArray(Row("graphics", "gr-x",
                new { resourceType = "section", resourceId = "sec-x", info = GraphicInfo("sec-x.png") },
                new() { ["organization"] = "org-x" })) }.ToString());

        List<Fileresponse> responses = await ImportSync(provider, stream.ToArray());

        Assert.Equal(HttpStatusCode.OK, responses[^1].Status);
        Graphic graphic = db.Graphics.Single(g => g.OfflineId == "gr-x");
        Assert.Equal(db.Organizations.Single(o => o.OfflineId == "org-x").Id, graphic.OrganizationId);
        Assert.Equal(db.Sections.Single(x => x.OfflineId == "sec-x").Id, graphic.ResourceId);
        Assert.Equal("https://s3/graphics/sec-x.png", (string?)JObject.Parse(graphic.Info!)["512"]!["content"]);
        FakeS3Service s3 = (FakeS3Service)provider.GetRequiredService<IS3Service>();
        Assert.Equal([0, 1, 2, 3], s3.GetFileBytes("graphics", "sec-x.png"));
    }

    [Fact]
    public async Task ImportSync_GraphicTheOrgAlreadyHas_IsReusedAndItsTitlePublished()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Mediafiles.Add(new Mediafile { Id = 70, PlanId = 44, S3File = "title.mp3" });
        db.Graphics.Add(new Graphic { Id = 71, OrganizationId = 40, ResourceType = "section", ResourceId = 45, MediafileId = 70, Archived = true });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        List<int> published = [];

        await ImportSync(provider, ProjectFile(("I_graphics", [Row("graphics", "gr-y",
            new { resourceType = "section", resourceId = 45, info = GraphicInfo("new.png") }, new() { ["organization"] = "40" })])), 43,
            setup: service => service.PublishTitle = id => { published.Add(id); return Task.CompletedTask; });

        Graphic graphic = db.Graphics.AsNoTracking().Single();
        Assert.Equal(71, graphic.Id);
        Assert.False(graphic.Archived);
        Assert.Equal("https://s3/graphics/new.png", (string?)JObject.Parse(graphic.Info!)["512"]!["content"]);
        Assert.Equal([70], published);
    }

    //the same new team and project, linked only by id attributes (ex. section-id) holding offline ids - no relationships
    private static JObject Attrs(string type, string id, object attributes) => Row(type, id, attributes);

    [Fact]
    public async Task ImportSync_IdAttributesMayHoldOfflineIds()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;

        List<Fileresponse> responses = await ImportSync(provider, SyncFile(
            ("B_organizations", [Attrs("organizations", "org-x", new { name = "Offline Team" })]),
            ("C_groups", [Attrs("groups", "grp-x", new { name = "All users", abbreviation = "all-users", allUsers = true, ownerId = "org-x" })]),
            ("C_organizationmemberships", [Attrs("organizationmemberships", "om-x", new { organizationId = "org-x", userId = "1", roleId = 2 })]),
            ("D_projects", [Attrs("projects", "proj-x", new { name = "Offline Project", organizationId = "org-x", groupId = "grp-x", projecttypeId = 1, ownerId = 1 })]),
            //a plan has no project-id attribute (online neither) - only the relationship
            ("E_plans", [Row("plans", "plan-x", new { name = "Offline Project", plantypeId = 1 }, new() { ["project"] = "proj-x" })]),
            //the title recording comes later in the file
            ("F_sections", [Attrs("sections", "sec-x", new { name = "Creation", sequencenum = 1, level = 3, planId = "plan-x", titleMediafileId = "mf-title" })]),
            ("G_passages", [Attrs("passages", "psg-x", new { sequencenum = 1, book = "GEN", reference = "1:1-5", sectionId = "sec-x" })]),
            ("H_mediafiles", [Attrs("mediafiles", "mf-title", new { originalFile = "title.mp3", s3file = "title.mp3", contentType = "audio/mpeg", planId = "plan-x", passageId = "psg-x" })])));

        Assert.True(responses[^1].Status == HttpStatusCode.OK, responses[^1].Message);
        Organization org = db.Organizations.Single(o => o.OfflineId == "org-x");
        Group group = db.Groups.Single(g => g.OfflineId == "grp-x");
        Assert.Equal(org.Id, group.OwnerId);
        Assert.Single(db.Organizationmemberships.Where(m => m.OrganizationId == org.Id && m.UserId == 1));
        Project project = db.Projects.Single(x => x.OfflineId == "proj-x");
        Assert.Equal(org.Id, project.OrganizationId);
        Assert.Equal(group.Id, project.GroupId);
        Plan plan = db.Plans.Single(x => x.OfflineId == "plan-x");
        Assert.Equal(project.Id, plan.ProjectId);
        Section section = db.Sections.Single(x => x.OfflineId == "sec-x");
        Assert.Equal(plan.Id, section.PlanId);
        Passage passage = db.Passages.Single(x => x.OfflineId == "psg-x");
        Assert.Equal(section.Id, passage.SectionId);
        Mediafile title = db.Mediafiles.Single(x => x.OfflineId == "mf-title");
        Assert.Equal(passage.Id, title.PassageId);
        Assert.Equal(title.Id, section.TitleMediafileId); //filled in by the second pass
    }

    [Fact]
    public async Task ImportSync_NewRecordings_GetTheOnlineCreateRules()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Mediafiles.Add(new Mediafile { Id = 80, PlanId = 44, PassageId = 46, VersionNumber = 3, S3File = "take3.mp3" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await ImportSync(provider, ProjectFile(("H_mediafiles", [
            Row("mediafiles", "mf-a", new { originalFile = "a.mp3", s3file = "a.mp3", contentType = "audio/mpeg", versionNumber = 1 },
                new() { ["plan"] = "44", ["passage"] = "46" }),
            Row("mediafiles", "mf-b", new { originalFile = "b.mp3", s3file = "b.mp3", contentType = "audio/mpeg", versionNumber = 2, eafUrl = "transcribed by AI" },
                new() { ["plan"] = "44", ["passage"] = "46" })])), 43);

        //each new take follows the latest one, as online - the client's own number doesn't count
        Assert.Equal(4, db.Mediafiles.Single(m => m.OfflineId == "mf-a").VersionNumber);
        Mediafile b = db.Mediafiles.Single(m => m.OfflineId == "mf-b");
        Assert.Equal(5, b.VersionNumber);
        Assert.Equal("", b.EafUrl);
        Assert.Single(db.Passagestatechanges.Where(p => p.PassageId == 46 && p.Comments == "transcribed by AI"));
    }

    [Fact]
    public async Task ImportSync_DateCreatedComesFromTheFile_DateUpdatedIsWhenTheServerSavedIt()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        DateTime sectionCreated = db.Sections.AsNoTracking().Single(x => x.Id == 45).DateCreated!.Value;
        DateTime clientCreated = new(2025, 6, 1, 10, 0, 0, DateTimeKind.Utc);
        DateTime clientUpdated = new(2025, 6, 2, 10, 0, 0, DateTimeKind.Utc);
        DateTime before = DateTime.UtcNow;

        await ImportSync(provider, ProjectFile(
            ("F_sections", [Row("sections", "45", new { name = "Renamed", dateCreated = clientCreated, dateUpdated = clientUpdated })]),
            ("G_passages", [Row("passages", "psg-new", new { sequencenum = 3, book = "GEN", reference = "1:3",
                dateCreated = clientCreated, dateUpdated = clientUpdated }, new() { ["section"] = "45" })])), 43);

        //a new row: made when the client made it, updated when the server saved it
        Passage passage = db.Passages.AsNoTracking().Single(x => x.OfflineId == "psg-new");
        Assert.Equal(clientCreated, passage.DateCreated);
        Assert.True(passage.DateUpdated >= before);
        //a changed row keeps when it was made
        Section section = db.Sections.AsNoTracking().Single(x => x.Id == 45);
        Assert.Equal("Renamed", section.Name);
        Assert.Equal(sectionCreated, section.DateCreated);
        Assert.True(section.DateUpdated >= before);
    }

    //every call stops as soon as it can: one row, or one table with nothing to do
    private static readonly Action<OfflineDataService> NoTime = service => service.SyncTimeBudgetSeconds = 0;

    //a new team whose first table (no users entry) has several rows, then a project with several of each
    private static byte[] ManyRowsFile() => SyncFile(
        ("B_organizations", [
            Row("organizations", "org-x", new { name = "Offline Team" }, new() { ["owner"] = "1" }),
            Row("organizations", "org-y", new { name = "Second Team" }, new() { ["owner"] = "1" }),
            Row("organizations", "org-z", new { name = "Third Team" }, new() { ["owner"] = "1" })]),
        ("C_groups", [Row("groups", "grp-x", new { name = "All users", abbreviation = "all-users", allUsers = true }, new() { ["owner"] = "org-x" })]),
        ("D_projects", [Row("projects", "proj-x", new { name = "Offline Project" },
            new() { ["organization"] = "org-x", ["group"] = "grp-x", ["projecttype"] = "1", ["owner"] = "1" })]),
        ("E_plans", [Row("plans", "plan-x", new { name = "Offline Project" }, new() { ["project"] = "proj-x", ["plantype"] = "1" })]),
        ("F_sections", [Row("sections", "sec-x", new { name = "Creation", sequencenum = 1, level = 3 },
            new() { ["plan"] = "plan-x", ["title-mediafile"] = "mf-title" })]),
        ("G_passages", [
            Row("passages", "psg-1", new { sequencenum = 1, book = "GEN", reference = "1:1" }, new() { ["section"] = "sec-x" }),
            Row("passages", "psg-2", new { sequencenum = 2, book = "GEN", reference = "1:2" }, new() { ["section"] = "sec-x" }),
            Row("passages", "psg-3", new { sequencenum = 3, book = "GEN", reference = "1:3" }, new() { ["section"] = "sec-x" })]),
        ("H_mediafiles", [
            Row("mediafiles", "mf-title", new { originalFile = "title.mp3", s3file = "title.mp3", contentType = "audio/mpeg", versionNumber = 1 },
                new() { ["plan"] = "plan-x", ["passage"] = "psg-1" }),
            Row("mediafiles", "mf-2", new { originalFile = "two.mp3", s3file = "two.mp3", contentType = "audio/mpeg", versionNumber = 2 },
                new() { ["plan"] = "plan-x", ["passage"] = "psg-1" }),
            Row("mediafiles", "mf-3", new { originalFile = "three.mp3", s3file = "three.mp3", contentType = "audio/mpeg", versionNumber = 1 },
                new() { ["plan"] = "plan-x", ["passage"] = "psg-2" })]));

    //what an import made, by offline id - comparable between databases
    private static List<string> Imported(AppDbContext db)
    {
        Dictionary<int, string?> sections = db.Sections.ToDictionary(x => x.Id, x => x.OfflineId);
        Dictionary<int, string?> passages = db.Passages.ToDictionary(x => x.Id, x => x.OfflineId);
        Dictionary<int, string?> media = db.Mediafiles.ToDictionary(x => x.Id, x => x.OfflineId);
        Dictionary<int, string?> plans = db.Plans.ToDictionary(x => x.Id, x => x.OfflineId);
        Dictionary<int, string?> projects = db.Projects.ToDictionary(x => x.Id, x => x.OfflineId);
        Dictionary<int, string?> orgs = db.Organizations.ToDictionary(x => x.Id, x => x.OfflineId);
        return [.. db.Organizations.Select(x => $"org {x.OfflineId} {x.Name}").AsEnumerable()
            .Concat(db.Groups.AsEnumerable().Select(x => $"group {x.OfflineId} of {orgs.GetValueOrDefault(x.OwnerId)}"))
            .Concat(db.Projects.AsEnumerable().Select(x => $"project {x.OfflineId} of {orgs.GetValueOrDefault(x.OrganizationId)}"))
            .Concat(db.Plans.AsEnumerable().Select(x => $"plan {x.OfflineId} of {projects.GetValueOrDefault(x.ProjectId)}"))
            .Concat(db.Sections.AsEnumerable().Select(x => $"section {x.OfflineId} of {plans.GetValueOrDefault(x.PlanId)} title {media.GetValueOrDefault(x.TitleMediafileId ?? 0)}"))
            .Concat(db.Passages.AsEnumerable().Select(x => $"passage {x.OfflineId} of {sections.GetValueOrDefault(x.SectionId)}"))
            .Concat(db.Mediafiles.AsEnumerable().Select(x => $"media {x.OfflineId} of {passages.GetValueOrDefault(x.PassageId ?? 0)} v{x.VersionNumber}"))
            .Order()];
    }

    [Fact]
    public async Task ImportSync_StoppingAfterEveryRow_EndsTheSameAsOneRun()
    {
        (ServiceProvider oneRun, AsyncServiceScope oneScope, AppDbContext oneDb) = await SyncProvider();
        await using ServiceProvider _p1 = oneRun;
        await using AsyncServiceScope _s1 = oneScope;
        (ServiceProvider resumed, AsyncServiceScope resumedScope, AppDbContext resumedDb) = await SyncProvider();
        await using ServiceProvider _p2 = resumed;
        await using AsyncServiceScope _s2 = resumedScope;

        List<Fileresponse> one = await ImportSync(oneRun, ManyRowsFile());
        List<Fileresponse> calls = await ImportSync(resumed, ManyRowsFile(), setup: NoTime, maxCalls: 500);

        Assert.Single(one);
        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        Assert.True(calls.Count > 20, $"only {calls.Count} calls - the import didn't stop after each row");
        List<string> expected = Imported(oneDb);
        Assert.Contains("org org-z Third Team", expected);
        Assert.Contains("section sec-x of plan-x title mf-title", expected);
        Assert.Equal(expected, Imported(resumedDb));
    }

    [Fact]
    public async Task ImportSync_ItfsBundle_StoppingAfterEveryRow_ImportsEveryFile()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        //an .itfs: an .itf per file
        byte[] first = SyncFile(("B_organizations", [
            Row("organizations", "org-a", new { name = "A" }, new() { ["owner"] = "1" }),
            Row("organizations", "org-b", new { name = "B" }, new() { ["owner"] = "1" }),
            Row("organizations", "org-c", new { name = "C" }, new() { ["owner"] = "1" })]));
        byte[] second = SyncFile(("B_organizations", [
            Row("organizations", "org-d", new { name = "D" }, new() { ["owner"] = "1" }),
            Row("organizations", "org-e", new { name = "E" }, new() { ["owner"] = "1" }),
            Row("organizations", "org-f", new { name = "F" }, new() { ["owner"] = "1" })]));
        using MemoryStream bundle = new();
        using (ZipArchive zip = new(bundle, ZipArchiveMode.Create, true))
            foreach ((string name, byte[] bytes) in new[] { ("first.itf", first), ("second.itf", second) })
            {
                using Stream entry = zip.CreateEntry(name).Open();
                entry.Write(bytes);
            }
        FakeS3Service s3 = (FakeS3Service)provider.GetRequiredService<IS3Service>();
        await s3.UploadFileAsync(new MemoryStream(bundle.ToArray()), true, "bundle.itfs", "imports");

        int fileIndex = 0, start = 0, calls = 0;
        Fileresponse fr;
        do
        {
            await using AsyncServiceScope call = provider.CreateAsyncScope();
            OfflineDataService service = (OfflineDataService)call.ServiceProvider.GetRequiredService<IOfflineDataService>();
            NoTime(service);
            fr = await service.ImportSyncFileAsync("bundle.itfs", fileIndex, start);
            string[] next = fr.Startindex.Split('/');
            fileIndex = int.Parse(next[0]);
            start = int.Parse(next[1]);
        } while (fr.Status == HttpStatusCode.PartialContent && ++calls < 100);

        Assert.True(fr.Status == HttpStatusCode.OK, fr.Message);
        Assert.Equal(["A", "B", "C", "D", "E", "F"], db.Organizations.Select(o => o.Name).Order().ToList());
    }

    //answers a linked recording's requests, and remembers which urls were asked for
    private sealed class FakeLinkHandler(Func<Uri, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Uri> Requested { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!);
            return Task.FromResult(answer(request.RequestUri!));
        }
    }

    private static HttpResponseMessage Audio(int size = 4) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[size]) };

    private static HttpResponseMessage Redirect(string to)
    {
        HttpResponseMessage r = new(HttpStatusCode.Found);
        r.Headers.Location = new Uri(to, UriKind.RelativeOrAbsolute);
        return r;
    }

    private static Mediafile Linked(string url) =>
        new() { PlanId = 44, OriginalFile = url, ContentType = "audio/mpeg/s3link", S3Folder = "plan-folder" };

    [Theory]
    [InlineData("https://faithbridge.multilingualai.com/audio/a.mp3", true)]
    [InlineData("https://faithbridge-media.s3.amazonaws.com/2026-12-01/a.mp3?AWSAccessKeyId=KEY&Signature=SIG&Expires=1796168277", true)]
    [InlineData("https://other-bucket.s3.amazonaws.com/a.mp3", false)]
    [InlineData("https://s3.amazonaws.com/faithbridge-media/a.mp3", false)]
    [InlineData("https://FaithBridge.MultilingualAI.com/a.mp3", true)]
    [InlineData("https://faithbridge.multilingualai.com:443/a.mp3", true)]
    [InlineData("http://faithbridge.multilingualai.com/a.mp3", false)]
    [InlineData("https://faithbridge.multilingualai.com:8443/a.mp3", false)]
    [InlineData("https://faithbridge.multilingualai.com.example.com/a.mp3", false)]
    [InlineData("https://example.com/faithbridge.multilingualai.com/a.mp3", false)]
    [InlineData("https://faithbridge.multilingualai.com@example.com/a.mp3", false)]
    [InlineData("https://user@faithbridge.multilingualai.com/a.mp3", false)]
    [InlineData("http://169.254.169.254/latest/meta-data/", false)]
    [InlineData("https://localhost/a.mp3", false)]
    [InlineData("file:///etc/passwd", false)]
    public void RecordingLinks_OnlyFaithBridgeOverHttps(string url, bool allowed) =>
        Assert.Equal(allowed, Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && MediafileService.IsAllowedLink(uri));

    //sends its headers, then never the file
    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task RecordingLink_FileThatNeverFinishes_IsRefusedInTime()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext _) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        MediafileService service = scope.ServiceProvider.GetRequiredService<MediafileService>();
        service.LinkHandler = new FakeLinkHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) });
        service.LinkTimeout = TimeSpan.FromMilliseconds(200);

        LinkNotAllowedException e = await Assert.ThrowsAsync<LinkNotAllowedException>(() =>
            service.FetchS3LinkAsync(Linked("https://faithbridge.multilingualai.com/audio/a.mp3"))).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Contains("too long", e.Reason);
    }

    [Fact]
    public async Task RecordingLink_FromFaithBridge_IsCopiedIntoTheRecordingsFolder()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext _) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        MediafileService service = scope.ServiceProvider.GetRequiredService<MediafileService>();
        //a redirect within FaithBridge is followed
        FakeLinkHandler handler = new(uri => uri.AbsolutePath == "/old/a.mp3"
            ? Redirect("/audio/a.mp3") : Audio(7));
        service.LinkHandler = handler;
        Mediafile m = Linked("https://faithbridge-media.s3.amazonaws.com/old/a.mp3?Signature=SIG");

        Assert.True(await service.FetchS3LinkAsync(m));

        Assert.Equal(2, handler.Requested.Count);
        Assert.Equal("audio/mpeg", m.ContentType);
        Assert.Equal("a.mp3", m.S3File);
        Assert.Equal("Generated By AI", m.EafUrl);
        FakeS3Service s3 = (FakeS3Service)provider.GetRequiredService<IS3Service>();
        Assert.Equal(7, s3.GetFileBytes("plan-folder", m.S3File!).Length);
    }

    [Theory]
    [InlineData("https://example.com/a.mp3")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("not a url")]
    public async Task RecordingLink_ElsewhereIsRefused_WithoutBeingRequested(string url)
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext _) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        MediafileService service = scope.ServiceProvider.GetRequiredService<MediafileService>();
        FakeLinkHandler handler = new(_ => Audio());
        service.LinkHandler = handler;

        LinkNotAllowedException e = await Assert.ThrowsAsync<LinkNotAllowedException>(() => service.FetchS3LinkAsync(Linked(url)));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, e.Errors[0].StatusCode);
        Assert.Empty(handler.Requested);
    }

    [Fact]
    public async Task RecordingLink_RedirectingElsewhere_IsRefused_WithoutFollowingIt()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext _) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        MediafileService service = scope.ServiceProvider.GetRequiredService<MediafileService>();
        FakeLinkHandler handler = new(_ => Redirect("http://10.0.0.5/internal"));
        service.LinkHandler = handler;

        await Assert.ThrowsAsync<LinkNotAllowedException>(() =>
            service.FetchS3LinkAsync(Linked("https://faithbridge.multilingualai.com/a.mp3")));

        Assert.Equal(["faithbridge.multilingualai.com"], handler.Requested.Select(u => u.Host));
    }

    [Fact]
    public async Task RecordingLink_TooLarge_IsRefused()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext _) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        MediafileService service = scope.ServiceProvider.GetRequiredService<MediafileService>();
        service.LinkHandler = new FakeLinkHandler(_ =>
        {
            HttpResponseMessage r = Audio();
            r.Content.Headers.ContentLength = MediafileService.MaxLinkBytes + 1;
            return r;
        });

        await Assert.ThrowsAsync<LinkNotAllowedException>(() =>
            service.FetchS3LinkAsync(Linked("https://faithbridge.multilingualai.com/a.mp3")));
    }

    [Fact]
    public async Task ImportSync_RecordingLinkedElsewhere_IsNotAdded_TheRestOfTheFileIs()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        List<Fileresponse> calls = await ImportSync(provider, ProjectFile(("H_mediafiles", [
            Row("mediafiles", "mf-bad", new { originalFile = "http://169.254.169.254/latest/meta-data/?X-Amz-Signature=SECRET", contentType = "audio/mpeg/s3link", versionNumber = 1 },
                new() { ["plan"] = "44", ["passage"] = "46" }),
            Row("mediafiles", "mf-ok", new { originalFile = "ok.mp3", s3file = "ok.mp3", contentType = "audio/mpeg", versionNumber = 1 },
                new() { ["plan"] = "44", ["passage"] = "46" })])), 43);

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        Assert.False(db.Mediafiles.Any(m => m.OfflineId == "mf-bad"));
        Assert.True(db.Mediafiles.Any(m => m.OfflineId == "mf-ok"));
        //the response says which wasn't added, and why - without the link
        string reports = string.Concat(calls.Select(c => c.Message));
        JObject rejected = Assert.Single(calls.SelectMany(c => JArray.Parse(c.Message)).OfType<JObject>(), r => r["rejected"] != null);
        Assert.Equal("mf-bad", (string?)rejected["id"]);
        Assert.Equal("mediafiles", (string?)rejected["type"]);
        Assert.Contains("link", (string?)rejected["rejected"]);
        Assert.DoesNotContain("169.254", reports);
        Assert.DoesNotContain("SECRET", reports);
    }

    //a section given a new title recording, made offline and later in the file, replaces the title it had
    [Theory]
    [InlineData("relationship", false, 0)]
    [InlineData("relationship", true, 0)]
    [InlineData("attribute", false, 0)]
    [InlineData("attribute", true, 0)]
    //the relationship wins over the id attribute, as in the first pass
    [InlineData("both", false, 70)]
    [InlineData("both", true, 70)]
    public async Task ImportSync_NewTitleRecordingLaterInTheFile_ReplacesTheOldTitle(string form, bool stopEachRow, int expected)
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Mediafiles.Add(new Mediafile { Id = 70, PlanId = 44, PassageId = 46, VersionNumber = 1, ContentType = "audio/mpeg", S3File = "old-title.mp3" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        Section seeded = db.Sections.Single(x => x.Id == 45);
        seeded.TitleMediafileId = 70;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        JObject section = form switch
        {
            "relationship" => Row("sections", "45", new { name = "Old name" }, new() { ["title-mediafile"] = "mf-new" }),
            "attribute" => Row("sections", "45", new { name = "Old name", titleMediafileId = "mf-new" }),
            _ => Row("sections", "45", new { name = "Old name", titleMediafileId = "mf-new" }, new() { ["title-mediafile"] = "70" }),
        };
        List<Fileresponse> calls = await ImportSync(provider, ProjectFile(
            ("F_sections", [section]),
            ("H_mediafiles", [Row("mediafiles", "mf-new", new { originalFile = "new.txt", contentType = "text/plain", versionNumber = 1 },
                new() { ["plan"] = "44" })])), 43, setup: stopEachRow ? NoTime : null, maxCalls: 100);

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        int newTitle = db.Mediafiles.AsNoTracking().Single(m => m.OfflineId == "mf-new").Id;
        Assert.Equal(expected == 0 ? newTitle : expected, db.Sections.AsNoTracking().Single(x => x.Id == 45).TitleMediafileId);
    }

    //propagating a section's publishing reaches the passages and recordings added with it, later in the file
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportSync_SectionPropagating_PublishesTheRecordingsAddedWithIt(bool stopEachRow)
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        List<PublishCheck> checks = [];
        List<string?> recordingsWhenChecked = [];

        List<Fileresponse> calls = await ImportSync(provider, ProjectFile(
            ("F_sections", [Row("sections", "45", new { publishTo = "{\"Public\": \"true\", \"Propagate\": \"true\"}" })]),
            ("G_passages", [Row("passages", "psg-new", new { sequencenum = 3, book = "GEN", reference = "1:3" }, new() { ["section"] = "45" })]),
            ("H_mediafiles", [Row("mediafiles", "mf-new", new { originalFile = "new.txt", contentType = "text/plain", versionNumber = 1 },
                new() { ["plan"] = "44", ["passage"] = "psg-new" })])), 43, maxCalls: 100,
            setup: service =>
            {
                if (stopEachRow)
                    NoTime(service);
                RecordPublishing(checks)(service);
                Func<Section, Section, Task<bool>> record = service.CheckSectionPublish!;
                service.CheckSectionPublish = (section, before) =>
                {
                    //what PublishPassages would find in the section now
                    using IServiceScope nowScope = provider.CreateScope();
                    AppDbContext now = nowScope.ServiceProvider.GetRequiredService<AppDbContext>();
                    recordingsWhenChecked.AddRange(now.Mediafiles.Where(m => m.Passage != null && m.Passage.SectionId == section.Id)
                        .Select(m => m.OfflineId));
                    return record(section, before);
                };
            });

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        PublishCheck check = Assert.Single(checks);
        Assert.Contains(PublishDestinations.Keys.Propagate, check.PublishTo);
        Assert.Equal(["mf-new"], recordingsWhenChecked);
        Assert.Equal(PublishDestinations.Public, db.Sections.AsNoTracking().Single(x => x.Id == 45).PublishTo);
    }

    //as the database's trigger: a new team or plan gets its slug when it's saved - the saving context doesn't see it
    private sealed class SlugTrigger : SaveChangesInterceptor
    {
        public IServiceProvider? Provider { get; set; }
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbContext, List<object>> adding = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context != null)
                adding.AddOrUpdate(eventData.Context, [.. eventData.Context.ChangeTracker.Entries()
                    .Where(e => e.State == EntityState.Added && e.Entity is Organization or Plan).Select(e => e.Entity)]);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context != null && adding.TryGetValue(eventData.Context, out List<object>? rows) && rows.Count > 0)
            {
                using IServiceScope scope = Provider!.CreateScope();
                AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                foreach (object row in rows)
                {
                    if (row is Organization { Slug: "" } o)
                        db.Organizations.Find(o.Id)!.Slug = $"team-{o.Id}";
                    else if (row is Plan { Slug: null or "" } p)
                        db.Plans.Find(p.Id)!.Slug = $"plan-{p.Id}";
                }
                _ = await db.SaveChangesAsync(cancellationToken);
            }
            return await base.SavedChangesAsync(eventData, result, cancellationToken);
        }
    }

    private static byte[] WithFiles(byte[] itf, params (string Name, byte[] Bytes)[] files)
    {
        using MemoryStream stream = new();
        stream.Write(itf);
        using (ZipArchive zip = new(stream, ZipArchiveMode.Update, true))
        {
            foreach ((string name, byte[] bytes) in files)
            {
                using Stream entry = zip.CreateEntry($"media/{name}").Open();
                entry.Write(bytes);
            }
        }
        return stream.ToArray();
    }

    //a recording's file goes where playing it later looks: the folder from the saved team and plan slugs
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportSync_RecordingInANewPlan_IsStoredWherePlaybackLooks(bool newTeam)
    {
        SlugTrigger trigger = new();
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider(trigger);
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        byte[] audio = [1, 2, 3, 4, 5];

        byte[] file = newTeam
            ? SyncFile(
                ("B_organizations", [Row("organizations", "org-x", new { name = "Offline Team" }, new() { ["owner"] = "1" })]),
                ("C_groups", [Row("groups", "grp-x", new { name = "All users", abbreviation = "all-users", allUsers = true }, new() { ["owner"] = "org-x" })]),
                ("D_projects", [Row("projects", "proj-x", new { name = "Offline Project" },
                    new() { ["organization"] = "org-x", ["group"] = "grp-x", ["projecttype"] = "1", ["owner"] = "1" })]),
                ("E_plans", [Row("plans", "plan-x", new { name = "Offline Project" }, new() { ["project"] = "proj-x", ["plantype"] = "1" })]),
                ("H_mediafiles", [Row("mediafiles", "mf-x", new { originalFile = "take.mp3", s3file = "take.mp3", contentType = "audio/mpeg", versionNumber = 1 },
                    new() { ["plan"] = "plan-x" })]))
            : ProjectFile(
                ("E_plans", [Row("plans", "plan-x", new { name = "Second Plan" }, new() { ["project"] = "43", ["plantype"] = "1" })]),
                ("H_mediafiles", [Row("mediafiles", "mf-x", new { originalFile = "take.mp3", s3file = "take.mp3", contentType = "audio/mpeg", versionNumber = 1 },
                    new() { ["plan"] = "plan-x" })]));

        List<Fileresponse> calls = await ImportSync(provider, WithFiles(file, ("take.mp3", audio)), newTeam ? 0 : 43);

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        //a later request, as playing it
        await using AsyncServiceScope later = provider.CreateAsyncScope();
        AppDbContext laterDb = later.ServiceProvider.GetRequiredService<AppDbContext>();
        Mediafile m = laterDb.Mediafiles.Single(x => x.OfflineId == "mf-x");
        string folder = later.ServiceProvider.GetRequiredService<MediafileService>().DirectoryName(m);
        Assert.EndsWith($"/plan-{m.PlanId}", folder);
        FakeS3Service s3 = (FakeS3Service)provider.GetRequiredService<IS3Service>();
        Assert.Equal(audio, s3.GetFileBytes(folder, m.S3File!));
    }

    //the real section publish (SectionRepository.CheckPublish): the recording added with the section is queued
    [Fact]
    public async Task ImportSync_SectionPropagating_QueuesTheRecordingAddedWithIt()
    {
        Environment.SetEnvironmentVariable("SIL_TR_PUBLISH_QUEUE", "https://sqs.example/APMPublishQueue-test.fifo");
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Bibles.Add(new Bible { Id = 90, BibleId = "ENGTST", BibleName = "Test Bible", Iso = "eng" });
        db.Organizationbibles.Add(new Organizationbible { Id = 91, BibleId = 90, OrganizationId = 40, Ownerorg = true });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        List<Fileresponse> calls = await ImportSync(provider, WithFiles(ProjectFile(
            ("F_sections", [Row("sections", "45", new { publishTo = "{\"Public\": \"true\", \"Propagate\": \"true\"}" })]),
            ("G_passages", [Row("passages", "psg-new", new { sequencenum = 3, book = "GEN", reference = "1:3" }, new() { ["section"] = "45" })]),
            ("H_mediafiles", [Row("mediafiles", "mf-new", new { originalFile = "new.mp3", s3file = "new.mp3", contentType = "audio/mpeg", versionNumber = 1 },
                new() { ["plan"] = "44", ["passage"] = "psg-new" })])), ("new.mp3", [1, 2, 3])), 43,
            setup: service => service.CheckSectionPublish = null);

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        int recording = db.Mediafiles.AsNoTracking().Single(m => m.OfflineId == "mf-new").Id;
        //(after queueing, Publish saves with ExecuteUpdate, which the in-memory database can't do - so Propagate being
        //taken out is checked with the other propagation tests, not here)
        Assert.Contains(((FakeSqsService)provider.GetRequiredService<ISQSService>()).Queued, q => q.GroupId == recording.ToString());
    }

    //out of time while publishing sections: the next call goes on with the ones left - none is published twice
    [Fact]
    public async Task ImportSync_PropagatingSections_OutOfTime_EachIsPublishedOnce()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Sections.Add(new Section { Id = 48, Name = "Second", Sequencenum = 2, Level = 3, PlanId = 44, State = "online", TranscriberId = 1 });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        List<PublishCheck> checks = [];
        const string propagate = "{\"Public\": \"true\", \"Propagate\": \"true\"}";

        List<Fileresponse> calls = await ImportSync(provider, ProjectFile(("F_sections", [
            Row("sections", "45", new { publishTo = propagate }),
            Row("sections", "48", new { publishTo = propagate })])), 43, maxCalls: 100,
            setup: service => { NoTime(service); RecordPublishing(checks)(service); });

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        Assert.Equal(HttpStatusCode.PartialContent, calls[^2].Status); //stopped between the two
        Assert.Equal([45, 48], checks.Select(c => c.Id));
        Assert.All(db.Sections.AsNoTracking().Where(x => x.Id == 45 || x.Id == 48),
            x => Assert.Equal(PublishDestinations.Public, x.PublishTo));
    }

    //a category the team already has is used, not added - and a recording later in the file finds it by the client's id,
    //in the same call or after a resume
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportSync_CategoryTheTeamAlreadyHas_IsFoundByItsOfflineIdAfterAResume(bool stopEachRow)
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
            ("C_artifactcategorys", [Row(categoryType, "ac-x", new { categoryname = "Notes" }, new() { ["organization"] = "40" })]),
            ("H_mediafiles", [Row("mediafiles", "mf-c", new { originalFile = "c.txt", contentType = "text/plain", versionNumber = 1 },
                new() { ["plan"] = "44", ["artifact-category"] = "ac-x" })])), 43, setup: stopEachRow ? NoTime : null, maxCalls: 100);

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        Assert.Equal("ac-x", Assert.Single(db.Artifactcategorys.AsNoTracking()).OfflineId);
        Assert.Equal(60, db.Mediafiles.AsNoTracking().Single(m => m.OfflineId == "mf-c").ArtifactCategoryId);
    }

    //a shared recording changed offline is published again, as online - but not one deleted offline
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportSync_SharedRecordingDeletedOffline_IsNotPublished(bool deleted)
    {
        Environment.SetEnvironmentVariable("SIL_TR_PUBLISH_QUEUE", "https://sqs.example/APMPublishQueue-test.fifo");
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Bibles.Add(new Bible { Id = 90, BibleId = "ENGTST", BibleName = "Test Bible", Iso = "eng" });
        db.Organizationbibles.Add(new Organizationbible { Id = 91, BibleId = 90, OrganizationId = 40, Ownerorg = true });
        db.Mediafiles.Add(new Mediafile { Id = 71, PlanId = 44, PassageId = 46, VersionNumber = 1, ContentType = "audio/mpeg",
            S3File = "shared.mp3", ReadyToShare = true, PublishTo = PublishDestinations.Public });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        List<Fileresponse> calls = await ImportSync(provider, ProjectFile(("H_mediafiles", [deleted
            ? Row("mediafiles", "71", new { archived = true })
            : Row("mediafiles", "71", new { transcription = "changed offline" })])), 43);

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        Assert.Equal(deleted, db.Mediafiles.AsNoTracking().Single(m => m.Id == 71).Archived);
        Assert.Equal(deleted ? 0 : 1, ((FakeSqsService)provider.GetRequiredService<ISQSService>()).Queued.Count);
    }

    [Fact]
    public async Task ImportSync_RecordingFolder_IsNotTakenFromTheFile()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        List<Fileresponse> calls = await ImportSync(provider, ProjectFile(("H_mediafiles", [
            Row("mediafiles", "mf-folder", new { originalFile = "a.txt", contentType = "text/plain", versionNumber = 1, s3folder = "someone-elses-plan/" },
                new() { ["plan"] = "44", ["passage"] = "46" })])), 43);

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        Assert.Null(db.Mediafiles.AsNoTracking().Single(m => m.OfflineId == "mf-folder").S3Folder);
    }

    //an .itfs whose first file is refused (its project was deleted): the second still finishes, publishing and all,
    //across as many calls as it takes - and the refusal is reported at the end
    [Fact]
    public async Task ImportSync_ItfsBundle_RefusedFileFirst_TheNextStillFinishesItsPublishing()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Projects.Add(new Project { Id = 49, Name = "Deleted project", OrganizationId = 40, GroupId = 41, OwnerId = 1, ProjecttypeId = 1 });
        db.Sections.Add(new Section { Id = 48, Name = "Second", Sequencenum = 2, Level = 3, PlanId = 44, State = "online", TranscriberId = 1 });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.Projects.Remove(db.Projects.Single(x => x.Id == 49)); //a delete archives it - an added row never starts archived
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        const string propagate = "{\"Public\": \"true\", \"Propagate\": \"true\"}";
        byte[] deleted = SyncFile(("D_projects", [Row("projects", "49", new { name = "Deleted project" }, new() { ["organization"] = "40" })]));
        byte[] active = ProjectFile(("F_sections", [
            Row("sections", "45", new { publishTo = propagate }),
            Row("sections", "48", new { publishTo = propagate })]));
        using MemoryStream bundle = new();
        using (ZipArchive zip = new(bundle, ZipArchiveMode.Create, true))
            foreach ((string name, byte[] bytes) in new[] { ("deleted.itf", deleted), ("active.itf", active) })
            {
                using Stream entry = zip.CreateEntry(name).Open();
                entry.Write(bytes);
            }
        FakeS3Service s3 = (FakeS3Service)provider.GetRequiredService<IS3Service>();
        await s3.UploadFileAsync(new MemoryStream(bundle.ToArray()), true, "refused.itfs", "imports");
        List<PublishCheck> checks = [];

        List<Fileresponse> calls = [];
        int fileIndex = 0, start = 0;
        do
        {
            await using AsyncServiceScope call = provider.CreateAsyncScope();
            OfflineDataService service = (OfflineDataService)call.ServiceProvider.GetRequiredService<IOfflineDataService>();
            NoTime(service);
            RecordPublishing(checks)(service);
            calls.Add(await service.ImportSyncFileAsync("refused.itfs", fileIndex, start));
            if (calls[^1].Status != HttpStatusCode.PartialContent)
                break;
            string[] next = calls[^1].Startindex.Split('/');
            fileIndex = int.Parse(next[0]);
            start = int.Parse(next[1]);
        } while (calls.Count < 100);

        Assert.Equal(HttpStatusCode.PartialContent, calls[^2].Status); //stopped between the two sections
        Assert.Equal([45, 48], checks.Select(c => c.Id));
        Assert.All(db.Sections.AsNoTracking().Where(x => x.Id == 45 || x.Id == 48),
            x => Assert.Equal(PublishDestinations.Public, x.PublishTo));
        //done, and the deleted project's file is reported
        Assert.Equal(HttpStatusCode.UnprocessableEntity, calls[^1].Status);
        Assert.Contains("deleted.itf", calls[^1].Message);
        Assert.Contains("Deleted project", calls[^1].Message);
    }

    //the section saved online after the client's last pull, then changed offline. Only someone else's save is a
    //conflict: the client's own (same user, same x-fp) isn't, even though it came after the pull
    [Theory]
    [InlineData("client-a", null, false)]       //this client saved it just before the connection dropped
    [InlineData("client-b", null, true)]        //the same user, on another device
    [InlineData("client-a", 2, true)]           //someone else
    [InlineData(null, null, true)]              //a request that doesn't say which client it is
    public async Task ImportSync_ChangedOnline_ByThisClientItself_IsNotAConflict(string? syncingClient, int? savedBy, bool reported)
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Users.Add(new User { Id = 2, Name = "Someone else", Email = "else@example.com", ExternalId = "else" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        //an online save from client-a: stamped with its user, its fingerprint and the time
        IHttpContextAccessor http = provider.GetRequiredService<IHttpContextAccessor>();
        http.HttpContext = new DefaultHttpContext();
        http.HttpContext.Request.Headers["x-fp"] = "client-a";
        await using (AsyncServiceScope online = provider.CreateAsyncScope())
        {
            AppDbContext onlineDb = (AppDbContext)online.ServiceProvider.GetRequiredService<AppDbContextResolver>().GetContext();
            onlineDb.Sections.Single(x => x.Id == 45).Name = "Saved online";
            await onlineDb.SaveChangesAsync(TestContext.Current.CancellationToken);
            Section saved = onlineDb.Sections.AsNoTracking().Single(x => x.Id == 45);
            Assert.Equal("client-a", saved.LastModifiedOrigin);
            Assert.Equal(1, saved.LastModifiedBy);
            Assert.True(saved.DateUpdated > LastSync);
            if (savedBy != null)
            {
                Section other = onlineDb.Sections.Single(x => x.Id == 45);
                other.LastModifiedBy = savedBy;
                other.LastModifiedOrigin = "client-a";
                await onlineDb.SaveChangesNoTimestampAsync(TestContext.Current.CancellationToken);
            }
        }
        if (syncingClient == null)
            http.HttpContext.Request.Headers.Remove("x-fp");
        else
            http.HttpContext.Request.Headers["x-fp"] = syncingClient;

        List<Fileresponse> responses = await ImportSync(provider, ProjectFile(
            ("F_sections", [Row("sections", "45", new { name = "Offline name" })])), 43);

        Assert.Equal(HttpStatusCode.OK, responses[^1].Status);
        Assert.Equal("Offline name", db.Sections.AsNoTracking().Single(x => x.Id == 45).Name);
        JArray report = JArray.Parse(responses[^1].Message);
        Assert.Equal(reported, report.Any(r => (string?)r["type"] == "section"));
    }

    //the report: offline, record the speaker's name and the vernacular, then a key term's translation; go online
    private static byte[] SpeakerAndTermFile() => ProjectFile(
        ("H_mediafiles", [
            Row("mediafiles", "mf-speaker", new { originalFile = "speaker.mp3", s3file = "speaker.mp3", contentType = "audio/mpeg", versionNumber = 1 },
                new() { ["plan"] = "44" }),
            Row("mediafiles", "mf-vern", new { originalFile = "vern.mp3", s3file = "vern.mp3", contentType = "audio/mpeg", versionNumber = 1 },
                new() { ["plan"] = "44", ["passage"] = "46" }),
            Row("mediafiles", "mf-term", new { originalFile = "term.mp3", s3file = "term.mp3", contentType = "audio/mpeg", versionNumber = 1 },
                new() { ["plan"] = "44" })]),
        ("I_intellectualpropertys", [Row("intellectualpropertys", "ip-1",
            new Dictionary<string, object> { ["rights-holder"] = "Speaker", ["offline-mediafile-id"] = "mf-speaker", ["last-modified-by"] = 2 },
            new() { ["organization"] = "40", ["release-mediafile"] = "mf-speaker" })]),
        ("J_orgkeytermtargets", [Row("orgkeytermtargets", "kt-1",
            new Dictionary<string, object> { ["term-index"] = 5, ["target"] = "word", ["offline-mediafile-id"] = "mf-term" },
            new() { ["organization"] = "40", ["mediafile"] = "mf-term" })]));

    [Fact]
    public async Task ImportSync_SpeakerAndTermTranslation_AreAddedOnce()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        List<Fileresponse> first = await ImportSync(provider, SpeakerAndTermFile(), 43);
        List<Fileresponse> again = await ImportSync(provider, SpeakerAndTermFile(), 43);

        Assert.Equal(HttpStatusCode.OK, first[^1].Status);
        Assert.Equal(HttpStatusCode.OK, again[^1].Status);
        Intellectualproperty ip = Assert.Single(db.IntellectualPropertys.AsNoTracking());
        Orgkeytermtarget kt = Assert.Single(db.Orgkeytermtargets.AsNoTracking());
        Assert.Equal(3, db.Mediafiles.AsNoTracking().Count());
        Assert.Equal(db.Mediafiles.Single(m => m.OfflineId == "mf-speaker").Id, ip.ReleaseMediafileId);
        Assert.Equal(db.Mediafiles.Single(m => m.OfflineId == "mf-term").Id, kt.MediafileId);
    }

    //the file as desktops before TT-7913 write it: a row made offline has no id, only its offline-id attribute, and
    //a link to one has no id
    private static byte[] WithoutOfflineIds(byte[] file)
    {
        using MemoryStream stream = new();
        stream.Write(file);
        using (ZipArchive zip = new(stream, ZipArchiveMode.Update, true))
        {
            foreach (ZipArchiveEntry entry in zip.Entries.Where(e => e.FullName.StartsWith("data/")).ToList())
            {
                string name = entry.FullName;
                JObject doc;
                using (StreamReader reader = new(entry.Open()))
                    doc = JObject.Parse(reader.ReadToEnd());
                foreach (JObject row in doc["data"]!.Cast<JObject>())
                {
                    if (!int.TryParse((string?)row["id"], out _))
                    {
                        row["attributes"]!["offline-id"] = row["id"];
                        row.Remove("id");
                    }
                    foreach (JObject link in (row["relationships"] as JObject)?.Properties().Select(p => p.Value["data"]).OfType<JObject>() ?? [])
                        if (!int.TryParse((string?)link["id"], out _))
                            link.Remove("id");
                }
                entry.Delete();
                WriteEntry(zip, name, doc.ToString());
            }
        }
        return stream.ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportSync_RowsWithoutIds_AreKnownByTheirOfflineIdAttribute(bool stopEachRow)
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        byte[] file = WithoutOfflineIds(SpeakerAndTermFile());

        List<Fileresponse> first = await ImportSync(provider, file, 43, setup: stopEachRow ? NoTime : null);
        List<Fileresponse> again = await ImportSync(provider, file, 43, setup: stopEachRow ? NoTime : null);

        Assert.Equal(HttpStatusCode.OK, first[^1].Status);
        Assert.Equal(HttpStatusCode.OK, again[^1].Status);
        Intellectualproperty ip = Assert.Single(db.IntellectualPropertys.AsNoTracking());
        Orgkeytermtarget kt = Assert.Single(db.Orgkeytermtargets.AsNoTracking());
        Assert.Equal("ip-1", ip.OfflineId);
        Assert.Equal("kt-1", kt.OfflineId);
        Assert.Equal(3, db.Mediafiles.AsNoTracking().Count());
        Assert.Equal(db.Mediafiles.Single(m => m.OfflineId == "mf-speaker").Id, ip.ReleaseMediafileId);
        Assert.Equal(db.Mediafiles.Single(m => m.OfflineId == "mf-term").Id, kt.MediafileId);
    }

    [Fact]
    public async Task ImportSync_LinkWithoutAnId_LeavesTheServersLink()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Mediafiles.Add(new Mediafile { Id = 48, PlanId = 44, OriginalFile = "source.mp3" });
        db.Mediafiles.Add(new Mediafile { Id = 49, PlanId = 44, OriginalFile = "take.mp3", SourceMediaId = 48 });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        List<Fileresponse> responses = await ImportSync(provider, WithoutOfflineIds(ProjectFile(
            ("H_mediafiles", [Row("mediafiles", "49", new { transcription = "changed" }, new() { ["source-media"] = "mf-offline" })]))), 43);

        Assert.Equal(HttpStatusCode.OK, responses[^1].Status);
        Mediafile take = db.Mediafiles.AsNoTracking().Single(m => m.Id == 49);
        Assert.Equal("changed", take.Transcription);
        Assert.Equal(48, take.SourceMediaId);
    }

    //offline: transcribe the vernacular (recorded online, or offline too), record a phrase back translation of it,
    //transcribe that. The web shows a back translation only when it's linked to its vernacular recording
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportSync_PhraseBackTranslation_IsAddedWithItsTranscription(bool vernacularMadeOffline)
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Artifacttypes.Add(new Artifacttype { Id = 90, Typename = "backtranslation" });
        if (!vernacularMadeOffline)
            db.Mediafiles.Add(new Mediafile { Id = 48, PlanId = 44, PassageId = 46, VersionNumber = 1, OriginalFile = "vern.mp3", S3File = "vern.mp3" });
        string vernId = vernacularMadeOffline ? "mf-vern" : "48";
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        static Dictionary<string, object?> Attributes(string file, string transcription, string sourceOfflineId = "") => new()
        {
            ["version-number"] = 1, ["eaf-url"] = "", ["audio-url"] = "media/" + file, ["s3file"] = "", ["duration"] = 3,
            ["content-type"] = "audio/mpeg", ["audio-quality"] = "", ["text-quality"] = "", ["transcription"] = transcription,
            ["original-file"] = file, ["filesize"] = 1234, ["position"] = 0, ["segments"] = "{}", ["languagebcp47"] = "English|en",
            ["link"] = false, ["ready-to-share"] = false, ["publish-to"] = "{}", ["performed-by"] = "Speaker",
            ["source-segments"] = "{\"start\":0,\"end\":3.2}", ["source-media-offline-id"] = sourceOfflineId, ["transcriptionstate"] = "transcribed",
            ["topic"] = "", ["last-modified-by"] = -1, ["resource-passage-id"] = -1,
        };

        List<Fileresponse> calls = await ImportSync(provider, WithoutOfflineIds(ProjectFile(
            ("H_mediafiles", [
                Row("mediafiles", "mf-pbt", Attributes("pbt1.mp3", "the beginning", vernacularMadeOffline ? vernId : ""), new() { ["plan"] = "44", ["passage"] = "46",
                    ["artifact-type"] = "90", ["source-media"] = vernId, ["recordedby-user"] = "1", ["last-modified-by-user"] = "1" }),
                Row("mediafiles", vernId, Attributes("vern.mp3", "vernacular"), new() { ["plan"] = "44", ["passage"] = "46", ["artifact-type"] = null })]))), 43);

        Assert.True(calls[^1].Status == HttpStatusCode.OK, calls[^1].Message);
        Mediafile vern = db.Mediafiles.AsNoTracking().Single(m => m.ArtifactTypeId == null);
        Assert.Equal("vernacular", vern.Transcription);
        Mediafile pbt = db.Mediafiles.AsNoTracking().Single(m => m.ArtifactTypeId == 90);
        Assert.Equal("the beginning", pbt.Transcription);
        Assert.Equal(46, pbt.PassageId);
        Assert.Equal(vern.Id, pbt.SourceMediaId);
        Assert.False(pbt.Archived);
    }

    //the desktop drops its offline copy of a row when the row comes back in its next data-changes pull. That pull
    //leaves out the client's own saves (same user and x-fp), so everything the sync wrote must not look like one
    [Fact]
    public async Task ImportSync_RowsItWrites_ComeBackInTheClientsNextPull()
    {
        (ServiceProvider provider, AsyncServiceScope scope, AppDbContext db) = await SyncProvider();
        await using ServiceProvider _p = provider;
        await using AsyncServiceScope _s = scope;
        SeedSyncProject(db);
        db.Users.Add(new User { Id = 2, Name = "Someone else", Email = "else@example.com", ExternalId = "else" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        IHttpContextAccessor http = provider.GetRequiredService<IHttpContextAccessor>();
        http.HttpContext = new DefaultHttpContext();
        http.HttpContext.Request.Headers["x-fp"] = "client-a";

        List<Fileresponse> calls = await ImportSync(provider, SpeakerAndTermFile(), 43);

        Assert.Equal(HttpStatusCode.OK, calls[^1].Status);
        Assert.Equal("client-a", http.HttpContext.GetFP()); //the request is the client's again
        //what the pull leaves out for this client
        static bool Hidden(BaseModel x) => x.LastModifiedBy == 1 && x.LastModifiedOrigin == "client-a";
        Assert.DoesNotContain(db.IntellectualPropertys.AsNoTracking().AsEnumerable(), Hidden);
        Assert.DoesNotContain(db.Orgkeytermtargets.AsNoTracking().AsEnumerable(), Hidden);
        Assert.DoesNotContain(db.Mediafiles.AsNoTracking().AsEnumerable(), Hidden);
        //changed by the user who imported them
        Assert.Equal(1, Assert.Single(db.IntellectualPropertys.AsNoTracking()).LastModifiedBy);
        Assert.Equal(1, Assert.Single(db.Orgkeytermtargets.AsNoTracking()).LastModifiedBy);
    }
}
