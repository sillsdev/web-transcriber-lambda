using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Resources.Annotations;
using JsonApiDotNetCore.Serialization.Objects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Newtonsoft.Json.Linq;
using SIL.Transcriber.Data;
using SIL.Transcriber.Definitions;
using SIL.Transcriber.Models;
using SIL.Transcriber.Utility;
using SIL.Transcriber.Utility.Extensions;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

namespace SIL.Transcriber.Services
{
    //Sync (.itf) import: the changes a client made while it couldn't reach the server, in any table it can write.
    //A row the client already had from the server has its server id; a row created offline has the client's own
    //(non-numeric) id, which is kept in OfflineId so a later sync of the same row finds it instead of adding it again.
    //Relationships may point at either kind of id. Tables are applied parents first, then a second pass fills in
    //links to rows that came later in the file (ex. a section's title recording).
    public partial class OfflineDataService
    {
        //Tables a sync file may add, change or archive rows in. Everything else (types, roles, workflow steps,
        //integrations...) is reference data the client can only point at.
        //Not here: users (UpdateUsers handles the profile fields a user can change).
        private static readonly HashSet<string> SyncWritableTables =
        [
            Tables.Organizations,
            Tables.Invitations,
            Tables.Graphics,
            Tables.Bibles,
            Tables.OrganizationMemberships,
            Tables.Groups,
            Tables.GroupMemberships,
            Tables.ArtifactCategorys,
            Tables.OrgWorkflowSteps,
            Tables.OrganizationSchemes,
            Tables.OrganizationSchemeSteps,
            Tables.OrganizationBibles,
            Tables.OrgKeyTerms,
            Tables.OrgKeyTermReferences,
            Tables.OrgKeyTermTargets,
            Tables.IntellectualPropertys,
            Tables.Projects,
            Tables.ProjectIntegrations,
            Tables.Plans,
            Tables.Sections,
            Tables.Passages,
            Tables.Mediafiles,
            Tables.Mediareplacements,
            Tables.PassageStateChanges,
            Tables.SectionResources,
            Tables.SectionResourceUsers,
            Tables.SharedResources,
            Tables.SharedResourceReferences,
            Tables.Discussions,
            Tables.Comments,
        ];

        //never taken from the file - the server owns these. date-updated is when the server saved it, and last-modified-by
        //the user importing (SyncSaveChangesAsync)
        private static readonly HashSet<string> SyncIgnoredAttributes =
            ["id-list", "date-updated", "last-modified-origin", "offline-id", "slug"];
        //...and per type. s3folder: the client doesn't know about it - a recording's file goes in its plan's folder
        //(a folder from the file would let it write over another plan's recordings)
        private static readonly Dictionary<Type, HashSet<string>> SyncIgnoredTypeAttributes = new()
        {
            { typeof(Mediafile), ["s3folder"] },
        };

        //taken from the file for a new row only - an existing row keeps the server's
        private static readonly HashSet<string> SyncCreateOnlyForAll = ["date-created"]; //when the client made it
        private static readonly Dictionary<Type, HashSet<string>> SyncCreateOnlyAttributes = new()
        {
            { typeof(Mediafile), ["audio-url", "s3file", "eaf-url", "published-as", "original-file"] },
        };


        //rows found or added this request, by offline id - a row added in this batch has no id until it's saved
        private readonly Dictionary<string, BaseModel> syncRowsByOfflineId = [];
        private readonly Dictionary<string, bool> syncRowExists = [];
        //the file being imported: its plan scopes recording offline ids (online, the same offline id may be in
        //another plan), and its upload keeps the offline ids matched to existing rows (see SyncFindEquivalent)
        private ZipArchive? syncArchive;
        private bool syncFileHasProject;
        private int syncFilePlan;
        private string syncAliasKey = "";
        private readonly List<Mediafile> syncToPublish = [];
        private readonly List<Invitation> syncToInvite = [];
        //sections and bibles added or changed, with the section as it was before (online publishing compares them)
        private readonly List<(BaseModel Row, BaseModel? Before)> syncToCheckPublish = [];

        //sends a new invitation's email - replaceable so tests don't send mail
        public Func<Invitation, Task> SendInvitationEmail { get; set; } = InvitationService.SendInvitationEmailAsync;

        //what saving a section online publishes: its title, the book titles, and with Propagate its passages' recordings
        //- replaceable so tests don't queue publishing
        public Func<Section, Section, Task<bool>>? CheckSectionPublish { get; set; }
        //what saving a bible online publishes: its titles
        public Func<Bible, Task>? PublishBibleTitles { get; set; }
        //what saving a graphic online publishes: the title recording it belongs to
        public Func<int, Task>? PublishTitle { get; set; }
        //what saving a shared resource online publishes: its title recording
        public Func<Sharedresource, Task>? PublishSharedResourceTitle { get; set; }

        private Task SyncPublishSharedResourceTitle(Sharedresource sr) =>
            PublishSharedResourceTitle != null ? PublishSharedResourceTitle(sr) : SharedResourceRepository.PublishTitle(sr);

        private async Task SyncPublishTitleAsync(int mediafileId)
        {
            if (PublishTitle != null)
                await PublishTitle(mediafileId);
            else
                _ = await mediaService.Publish(mediafileId, PublishDestinations.Public);
        }

        //a graphic's resource-type, and the table its resource-id is in
        private Type? SyncGraphicResourceType(string resourceType) => resourceType switch
        {
            "category" => typeof(Artifactcategory),
            _ => SyncEntityType(resourceType + "s") ?? SyncEntityType(resourceType),
        };

        //resource-id isn't a relationship, so a resource made offline is sent by its offline id - look it up.
        //onlyMissing: the relink pass - a resource later in the file
        private void SyncGraphicResource(Graphic graphic, ResourceObject ro, List<string> changed, bool onlyMissing)
        {
            //named as the other attributes may be: resource-id or resourceId
            object? raw = ro.Attributes?.FirstOrDefault(a => a.Key == "resource-id" || a.Key.CamelToKebab() == "resource-id").Value;
            if (raw is not JsonElement { ValueKind: JsonValueKind.String } text)
                return;
            string rawId = text.GetString() ?? "";
            if (int.TryParse(rawId, out int id))
            {
                if (!onlyMissing && graphic.ResourceId != id)
                {
                    graphic.ResourceId = id;
                    changed.Add(nameof(Graphic.ResourceId));
                }
                return;
            }
            //the relink pass applies it even over a resource the graphic already has: the client's change replaced it
            Type? type = SyncGraphicResourceType(graphic.ResourceType);
            if (type == null)
                return;
            //a resource added in this batch has its id once it's saved - each table is saved before the next
            BaseModel? resource = SyncFindByOfflineId(type, rawId);
            if (resource != null && resource.Id > 0 && graphic.ResourceId != resource.Id)
            {
                graphic.ResourceId = resource.Id;
                changed.Add(nameof(Graphic.ResourceId));
            }
        }

        //as online: new images in info are uploaded and replaced by their url
        private async Task SyncGraphicImages(Graphic graphic)
        {
            try
            {
                graphic.Info = await GraphicService.SaveImages(_S3Service, JObject.Parse(graphic.Info ?? "{}"));
            }
            catch (Newtonsoft.Json.JsonReaderException ex)
            {
                Logger.LogWarning("Sync import: graphic {Id} info not readable: {Msg}", graphic.OfflineId ?? graphic.Id.ToString(), ex.Message);
            }
        }

        //a table's rows as the import reads them: attribute values left as json (SyncApplyAttributes reads them)
        private static readonly JsonSerializerOptions SyncReadOptions = ((IJsonApiOptions)new JsonApiOptions()).SerializerReadOptions;
        private static IList<ResourceObject> SyncReadRows(ZipArchiveEntry entry)
        {
            IList<ResourceObject> rows = JsonSerializer.Deserialize<Document>(new StreamReader(entry.Open()).ReadToEnd(), SyncReadOptions)?.Data.ManyValue ?? [];
            //desktops before TT-7913 send a row made offline without an id - its offline id is only in the attribute
            foreach (ResourceObject ro in rows.Where(r => string.IsNullOrEmpty(r.Id)))
            {
                string offlineId = GetAttributeId(ro, "offline-id", "offlineId");
                if (offlineId != "" && !IsNumber(offlineId)) //a number would be taken for a server id
                    ro.Id = offlineId;
            }
            return rows;
        }

        private static bool SyncPropagates(Section section) =>
            section.PublishTo?.Contains(PublishDestinations.Keys.Propagate) ?? false;

        //once the whole file is in (rows, links, offline ids): the publishing of the file's sections that propagate
        //to their recordings, as saving them online does - now that their new passages and recordings are there.
        //Each section is saved as it's done (Propagate taken out), so a call that runs out of time leaves only the
        //rest marked. Returns false when there wasn't time for them all - a call with nothing else to do does one.
        private async Task<bool> SyncPropagateSectionsAsync(ZipArchive archive, DateTime dtBail, bool nothingElseDone, List<string> report)
        {
            ZipArchiveEntry? entry = SyncDataEntries(archive).FirstOrDefault(e => SyncTableName(e) == Tables.Sections);
            if (entry == null)
                return true;
            bool first = nothingElseDone;
            foreach (ResourceObject ro in SyncReadRows(entry))
            {
                if (SyncFindExisting(typeof(Section), ro) is not Section { Archived: false } section || !SyncPropagates(section))
                    continue;
                if (!first && DateTime.Now > dtBail)
                    return false;
                first = false;
                try
                {
                    //what it was before isn't known on a resumed import - none, so the change is seen, as at the first save
                    Section before = (Section)section.ShallowCopy();
                    before.PublishTo = PublishDestinations.None;
                    string? publishTo = section.PublishTo;
                    _ = await SyncCheckSectionPublish(section, before);
                    if (section.PublishTo != publishTo) //Propagate is taken out once it's done
                    {
                        section.DateUpdated = DateTime.UtcNow;
                        await SyncSaveChangesAsync();
                    }
                }
                catch (Exception ex)
                {
                    //it stays marked to propagate - the client is told, and saving the section online tries again
                    Logger.LogError(ex, "Sync import: publishing section {Id} failed", section.Id);
                    report.Add(SyncFailedReport(section, "it couldn't be published"));
                }
            }
            return true;
        }

        //a report entry for a new row that couldn't be added: {type, id (the client's), rejected (why)} - the
        //changes report's other entries are {type, online, imported}. The reason never holds a link (signed urls).
        private static string SyncRejectedReport(ResourceType rt, string? id, string reason) =>
            JsonSerializer.Serialize(new { type = rt.PublicName, id, rejected = reason });

        //a report entry for a row that went in but whose online follow-up (publishing) failed:
        //{type, id (the server's - the row is saved, the client gets it in its next pull), failed (why)}
        private string SyncFailedReport(BaseModel row, string reason) =>
            JsonSerializer.Serialize(new { type = _resourceGraph.GetResourceType(row.GetType()).PublicName, id = row.Id.ToString(), failed = reason });

        private Task<bool> SyncCheckSectionPublish(Section section, Section before) =>
            CheckSectionPublish != null ? CheckSectionPublish(section, before) : SectionRepository.CheckPublish(section, before);

        private Task SyncPublishBibleTitles(Bible bible)
        {
            if (PublishBibleTitles != null)
                return PublishBibleTitles(bible);
            dbContext.Entry(bible).Reference(b => b.IsoMediafile).Load();
            dbContext.Entry(bible).Reference(b => b.BibleMediafile).Load();
            return BibleRepository.PublishTitles(bible);
        }

        private static readonly MethodInfo SyncFindByOfflineIdMethod = typeof(OfflineDataService)
            .GetMethod(nameof(SyncQueryByOfflineId), BindingFlags.NonPublic | BindingFlags.Instance)!;
        private static readonly MethodInfo SerializeMethod = typeof(OfflineDataService)
            .GetMethod(nameof(Serialize), BindingFlags.NonPublic | BindingFlags.Instance)!;

        private static string SyncKey(Type type, string id) => $"{type.Name}|{id}";

        //the data entries in the order their rows must be applied: parents before the rows that point at them
        private List<ZipArchiveEntry> SyncDataEntries(ZipArchive archive)
        {
            return [.. archive.Entries
                .Where(e => e.FullName.StartsWith("data", StringComparison.Ordinal) && e.Name.Length > 2)
                .OrderBy(e => TableOrder.TryGetValue(SyncTableName(e), out char order) ? order : e.Name[0])
                .ThenBy(e => e.Name, StringComparer.Ordinal)];
        }
        private static string SyncTableName(ZipArchiveEntry entry) => Path.GetFileNameWithoutExtension(entry.Name[2..]);

        //the model a table's rows are, ex. "sections" -> Section
        private Type? SyncEntityType(string table)
        {
            foreach (ResourceType rt in _resourceGraph.GetResourceTypes())
            {
                if ((rt.PublicName == table || NormalizeTableName(rt.ClrType.Name) == table)
                    && typeof(BaseModel).IsAssignableFrom(rt.ClrType)
                    && dbContext.Model.FindEntityType(rt.ClrType) != null)
                    return rt.ClrType;
            }
            return null;
        }

        private T? SyncQueryByOfflineId<T>(string offlineId) where T : BaseModel
        {
            IQueryable<T> query = dbContext.Set<T>().Where(x => x.OfflineId == offlineId);
            //a recording's offline id is unique in its plan, not everywhere - as online (plan, offline id)
            if (query is IQueryable<Mediafile> media && SyncMediaPlan() is int plan)
                query = (IQueryable<T>)(object)media.Where(m => m.PlanId == plan);
            //a live row wins over an archived one with the same offline id
            List<T> rows = [.. query.OrderBy(x => x.Id)];
            return rows.OrderBy(x => x is IArchive a && a.Archived).FirstOrDefault();
        }

        //the plan the file's recordings are in - null for a file without a project (organization rows only);
        //0 until the file's plan is on the server (a new project: none of its recordings are there yet either)
        private int? SyncMediaPlan()
        {
            if (!syncFileHasProject || syncArchive == null)
                return null;
            if (syncFilePlan <= 0)
                syncFilePlan = SyncFilePlanId(syncArchive);
            return syncFilePlan;
        }

        //what a row found by its offline id is kept under for the rest of the request
        private string SyncOfflineKey(Type type, string offlineId) =>
            type == typeof(Mediafile) && SyncMediaPlan() is int plan ? $"{type.Name}|{plan}|{offlineId}" : SyncKey(type, offlineId);

        private BaseModel? SyncFindByOfflineId(Type type, string offlineId)
        {
            string key = SyncOfflineKey(type, offlineId);
            if (syncRowsByOfflineId.TryGetValue(key, out BaseModel? row))
                return row;
            row = (BaseModel?)SyncFindByOfflineIdMethod.MakeGenericMethod(type).Invoke(this, [offlineId]);
            //matched to an existing row that has since been given another of the client's offline ids
            if (row == null && syncAliasKey != ""
                && GetCopiedId(NormalizeTableName(type.Name), syncAliasKey, offlineId) is int aliasId)
                row = (BaseModel?)dbContext.Find(type, aliasId);
            if (row != null)
                syncRowsByOfflineId[key] = row;
            return row;
        }

        private bool SyncExists(Type type, int id)
        {
            if (id <= 0)
                return false;
            string key = SyncKey(type, id.ToString());
            if (!syncRowExists.TryGetValue(key, out bool exists))
            {
                exists = dbContext.Find(type, id) != null;
                syncRowExists[key] = exists;
            }
            return exists;
        }

        //A link in the file: a server id, or the offline id of a row added offline.
        //Id > 0: a saved row. Row only: added in this batch, not saved yet. Neither: not found.
        private (int Id, BaseModel? Row) SyncResolve(Type type, string? rawId)
        {
            if (string.IsNullOrEmpty(rawId))
                return (0, null);
            if (int.TryParse(rawId, out int id))
                return SyncExists(type, id) ? (id, null) : (0, null);
            BaseModel? row = SyncFindByOfflineId(type, rawId);
            return row == null ? (0, null) : (row.Id, row.Id > 0 ? null : row);
        }

        private BaseModel? SyncFindExisting(Type type, ResourceObject ro)
        {
            return string.IsNullOrEmpty(ro.Id)
                ? null
                : int.TryParse(ro.Id, out int id)
                    ? id > 0 ? (BaseModel?)dbContext.Find(type, id) : null
                    : SyncFindByOfflineId(type, ro.Id);
        }

        private static bool SyncArchivedFlag(ResourceObject ro)
        {
            return ro.Attributes != null
                && ro.Attributes.TryGetValue("archived", out object? raw)
                && raw is JsonElement { ValueKind: JsonValueKind.True };
        }

        private static bool SyncIsArchived(BaseModel row) => row is IArchive { Archived: true };

        private static void SyncSet(BaseModel target, PropertyInfo property, object? value, List<string> changed)
        {
            if (value == null && property.PropertyType.IsValueType && Nullable.GetUnderlyingType(property.PropertyType) == null)
                return;
            if (Equals(property.GetValue(target), value))
                return;
            property.SetValue(target, value);
            changed.Add(property.Name);
        }

        private void SyncApplyAttributes(BaseModel target, ResourceObject ro, ResourceType rt, IEntityType et, bool isNew, List<string> changed)
        {
            if (ro.Attributes == null)
                return;
            HashSet<string> createOnly = isNew ? []
                : [.. SyncCreateOnlyForAll, .. SyncCreateOnlyAttributes.GetValueOrDefault(target.GetType()) ?? []];
            HashSet<string> ignored = SyncIgnoredTypeAttributes.GetValueOrDefault(target.GetType()) ?? [];
            foreach (KeyValuePair<string, object?> row in ro.Attributes)
            {
                //a value that isn't there never clears the server's
                if (row.Value is not JsonElement element || element.ValueKind == JsonValueKind.Null)
                    continue;
                AttrAttribute? attr = SyncAttr(rt, row.Key);
                if (attr == null || !attr.Property.CanWrite
                    || SyncIgnoredAttributes.Contains(attr.PublicName) || ignored.Contains(attr.PublicName)
                    || createOnly.Contains(attr.PublicName))
                    continue;
                IProperty? property = et.FindProperty(attr.Property.Name);
                if (property == null || property.IsPrimaryKey()) //not stored
                    continue;
                //a graphic's resource-id sent as an offline id is looked up by SyncGraphicResource
                if (target is Graphic && attr.PublicName == "resource-id" && element.ValueKind == JsonValueKind.String)
                    continue;
                //an id attribute (ex. section-id) may hold a server id or an offline id, as a relationship may. A row
                //that isn't there is left alone - a bad id would fail the whole save; a null relationship clears it
                if (element.ValueKind is JsonValueKind.String or JsonValueKind.Number && SyncForeignKeyOf(property) is IForeignKey idFk)
                {
                    _ = SyncLinkForeignKey(target, idFk, element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText(), changed);
                    continue;
                }
                object? value;
                try
                {
                    value = element.Deserialize(attr.Property.PropertyType);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
                {
                    Logger.LogWarning("Sync import: {Type} {Id} attribute {Attr} not readable: {Msg}", rt.PublicName, ro.Id, attr.PublicName, ex.Message);
                    continue;
                }
                if (value is DateTime date)
                    value = date.SetKindUtc();
                SyncSet(target, attr.Property, value, changed);
            }
        }

        //an attribute as the model names it (plan-id), or as a client may (planId)
        private static AttrAttribute? SyncAttr(ResourceType rt, string key) =>
            rt.Attributes.FirstOrDefault(a => a.PublicName == key) ?? rt.Attributes.FirstOrDefault(a => a.PublicName == key.CamelToKebab());

        //the single-column foreign key an id property is part of
        private static IForeignKey? SyncForeignKeyOf(IProperty property) =>
            property.IsForeignKey() ? property.GetContainingForeignKeys().FirstOrDefault(fk => fk.Properties.Count == 1) : null;

        //points target at the row rawId names - a server id, or an offline id (a row added offline, maybe in this file).
        //Returns false when that row isn't there (yet) - the link is left as it was, for the second pass to fill in.
        private bool SyncLinkForeignKey(BaseModel target, IForeignKey fk, string? rawId, List<string> changed)
        {
            IProperty property = fk.Properties[0];
            PropertyInfo? fkInfo = property.PropertyInfo;
            PropertyInfo? navInfo = fk.DependentToPrincipal?.PropertyInfo;
            (int id, BaseModel? added) = SyncResolve(fk.PrincipalEntityType.ClrType, rawId);
            if (id > 0 && fkInfo != null)
                SyncSet(target, fkInfo, id, changed);
            else if (id > 0 || added != null)
            {
                //an unsaved row (its id comes with the save), or a foreign key that isn't a property of the model
                BaseModel? principal = added ?? (BaseModel?)dbContext.Find(fk.PrincipalEntityType.ClrType, id);
                if (principal == null || navInfo == null)
                    return false;
                if (navInfo.GetValue(target) != principal)
                {
                    navInfo.SetValue(target, principal);
                    changed.Add(property.Name);
                }
            }
            else
                return false;
            return true;
        }

        //the relink pass for id attributes: an offline id whose row came later in the file. It's applied even over a
        //link the row already has - the client's change replaces it (ex. a new title recording), as the first pass
        //would have if the row had been there. Read again from the file, so a resumed import does the same.
        private void SyncRelinkIdAttributes(BaseModel target, ResourceObject ro, ResourceType rt, IEntityType et, List<string> changed)
        {
            if (ro.Attributes == null)
                return;
            //a relationship sets the same link after the id attribute, so it wins - as in the first pass
            HashSet<IForeignKey> byRelationship = SyncRelationshipForeignKeys(ro, rt, et);
            foreach (KeyValuePair<string, object?> row in ro.Attributes)
            {
                if (row.Value is not JsonElement { ValueKind: JsonValueKind.String } element)
                    continue;
                string? rawId = element.GetString();
                if (string.IsNullOrEmpty(rawId) || int.TryParse(rawId, out _))
                    continue;
                AttrAttribute? attr = SyncAttr(rt, row.Key);
                IProperty? property = attr == null ? null : et.FindProperty(attr.Property.Name);
                if (property == null || SyncForeignKeyOf(property) is not IForeignKey fk || byRelationship.Contains(fk))
                    continue;
                _ = SyncLinkForeignKey(target, fk, rawId, changed);
            }
        }

        //the foreign keys the row's to-one relationships set
        private static HashSet<IForeignKey> SyncRelationshipForeignKeys(ResourceObject ro, ResourceType rt, IEntityType et)
        {
            HashSet<IForeignKey> fks = [];
            if (ro.Relationships == null)
                return fks;
            foreach (KeyValuePair<string, RelationshipObject?> row in ro.Relationships)
            {
                if (row.Value == null || !row.Value.Data.IsAssigned || row.Value.Data.ManyValue != null)
                    continue;
                RelationshipAttribute? rel = rt.Relationships.FirstOrDefault(r => r.PublicName == row.Key)
                    ?? rt.Relationships.FirstOrDefault(r => r.PublicName == row.Key.CamelToKebab());
                if (rel is HasOneAttribute && et.FindNavigation(rel.Property.Name) is { IsOnDependent: true } nav)
                    _ = fks.Add(nav.ForeignKey);
            }
            return fks;
        }

        //onlyMissing: the relink pass - apply the offline-id links that couldn't be resolved the first time (even over
        //the link the row had, which the client's change replaced), change nothing else
        private bool SyncApplyRelationships(BaseModel target, ResourceObject ro, ResourceType rt, IEntityType et, List<string> changed, bool onlyMissing)
        {
            bool unresolved = false;
            if (ro.Relationships == null)
                return unresolved;
            foreach (KeyValuePair<string, RelationshipObject?> row in ro.Relationships)
            {
                if (row.Value == null || !row.Value.Data.IsAssigned || row.Value.Data.ManyValue != null)
                    continue;
                RelationshipAttribute? rel = rt.Relationships.FirstOrDefault(r => r.PublicName == row.Key)
                    ?? rt.Relationships.FirstOrDefault(r => r.PublicName == row.Key.CamelToKebab());
                if (rel is not HasOneAttribute)
                    continue;
                INavigation? nav = et.FindNavigation(rel.Property.Name);
                if (nav == null || !nav.IsOnDependent || nav.ForeignKey.Properties.Count != 1)
                    continue;
                IProperty fk = nav.ForeignKey.Properties[0];
                PropertyInfo? fkInfo = fk.PropertyInfo;
                string? rawId = row.Value.Data.SingleValue?.Id;
                //a link to a row made offline, from a desktop that doesn't send its id (see SyncReadRows): not a cleared
                //link, so the server's is kept - UpdateOfflineIds links the ones that have an offline id attribute
                if (row.Value.Data.SingleValue != null && string.IsNullOrEmpty(rawId))
                    continue;
                if (onlyMissing)
                {
                    if (rawId == null || int.TryParse(rawId, out _))
                        continue;
                }
                if (rawId != null && SyncLinkForeignKey(target, nav.ForeignKey, rawId, changed))
                    continue;
                if (rawId == null)
                {
                    if (fkInfo != null && fk.IsNullable)
                        SyncSet(target, fkInfo, null, changed);
                    else if (fkInfo == null && fk.IsNullable && rel.Property.GetValue(target) != null)
                    {
                        rel.Property.SetValue(target, null);
                        changed.Add(fk.Name);
                    }
                }
                else
                {
                    //not there yet: keep the offline id where the model has a place for it (UpdateOfflineIds reads those)
                    unresolved = true;
                    PropertyInfo? offline = rt.Attributes
                        .FirstOrDefault(a => a.PublicName == $"offline-{rel.PublicName}-id")?.Property;
                    if (offline != null && offline.CanWrite && !int.TryParse(rawId, out _))
                        SyncSet(target, offline, rawId, changed);
                }
            }
            return unresolved;
        }

        //a new row that is already on the server under another id - the lookups the services use when creating
        private BaseModel? SyncFindEquivalent(BaseModel row)
        {
            return row switch
            {
                Groupmembership gm when gm.GroupId > 0 && gm.UserId > 0 =>
                    dbContext.Groupmemberships.FirstOrDefault(GroupMembershipService.Same(gm.GroupId, gm.UserId)),
                Organizationmembership om when om.OrganizationId > 0 && om.UserId > 0 =>
                    dbContext.Organizationmemberships.FirstOrDefault(OrganizationService.SameMembership(om.OrganizationId, om.UserId)),
                Graphic g when g.OrganizationId > 0 && g.ResourceId > 0 =>
                    dbContext.Graphics.FirstOrDefault(GraphicService.Same(g.OrganizationId, g)),
                Artifactcategory ac when ac.OrganizationId > 0 =>
                    dbContext.Artifactcategorys.FirstOrDefault(ArtifactCategoryService.Same(ac.OrganizationId.Value, ac)),
                _ => null,
            };
        }

        //rules the online path applies to every write
        private void SyncFixup(BaseModel row)
        {
            switch (row)
            {
                case Discussion d when d.ArtifactCategoryId > 0:
                    d.ArtifactCategoryId = ValidArtifactCategory(d.ArtifactCategoryId);
                    break;
                case Mediafile m:
                    if (m.ArtifactCategoryId > 0)
                        m.ArtifactCategoryId = ValidArtifactCategory(m.ArtifactCategoryId);
                    if (m.SourceMediaId == null && m.OfflineSourceMediaId == null && m.SourceMediaOfflineId != null)
                        m.OfflineSourceMediaId = m.SourceMediaOfflineId;
                    break;
            }
        }

        //What creating the row online does first (defaults, a recording's file). Returns why the row can't be added
        //and is skipped (ex. a recording with no plan), or null.
        private async Task<string?> SyncBeforeCreateAsync(BaseModel row, ZipArchive archive)
        {
            switch (row)
            {
                case Discussion d:
                    DiscussionService.ApplyCreateRules(d, CurrentUser());
                    break;
                case Mediafile m:
                    if (m.PlanId <= 0)
                        return "its plan wasn't found"; //every recording belongs to a plan - its folder comes from it
                    //the file, as online: none for text, or for a resource's recording (it shares the resource's
                    //file); fetched for a link; else it's in the sync file under its own name (online the client
                    //uploads it to a new name)
                    bool needsFile = !(m.ContentType?.StartsWith("text") ?? false) && m.ResourcePassageId == null;
                    try
                    {
                        if (needsFile && await mediaService.FetchS3LinkAsync(m))
                            needsFile = false;
                    }
                    catch (LinkNotAllowedException e)
                    {
                        //online the create is refused; here the rest of the file still goes in
                        //only the host - the rest of a signed url grants access to the file
                        string host = Uri.TryCreate(e.Url, UriKind.Absolute, out Uri? link) ? link.Host : "(not a url)";
                        Logger.LogWarning("Sync import: recording {Id} not added - {Reason} (host {Host})", m.OfflineId, e.Reason, host);
                        return $"its link can't be fetched: {e.Reason}";
                    }
                    if (needsFile)
                    {
                        string originalS3 = m.S3File ?? "";
                        m.S3File = await mediaService.GetNewFileNameAsync(m);
                        await CopyMediaFile(originalS3, m, archive);
                    }
                    //the version, defaults... - recordings are saved one at a time, so an earlier take in this
                    //file is already there to count
                    MediafileDefinition.ApplyCreateRules(dbContext, m, m.Passage?.Id ?? m.PassageId);
                    break;
            }
            return null;
        }

        private void SyncAfterUpdate(BaseModel row, List<string> changed, BaseModel? before = null)
        {
            //a delete publishes nothing online
            if (row is Section or Bible or Graphic or Sharedresource && row is IArchive { Archived: false })
                syncToCheckPublish.Add((row, before));
            switch (row)
            {
                case Invitation inv when inv.Accepted && changed.Contains(nameof(Invitation.Accepted)):
                    SyncAcceptInvitation(inv);
                    break;
                case Mediafile m when m.ReadyToShare && !m.Archived:
                    syncToPublish.Add(m); //as an online update would - after it's saved
                    break;
            }
        }

        //as an online accept: the invitee joins the org (and its all-users group) and the invitation's group
        private void SyncAcceptInvitation(Invitation inv)
        {
            User? user = CurrentUser();
            Organization? org = dbContext.Organizations.Find(inv.OrganizationId);
            if (user == null || org == null || org.Archived)
                return;
            InvitationService.Accept(dbContext, HttpContext, user, org, inv, inv);
            //so everyone in the org gets the user with their next datachanges
            User? tracked = dbContext.Users.Find(user.Id);
            tracked?.DateUpdated = DateTime.UtcNow;
        }

        //only the person invited may change an invitation - as online (the address as saved, not as sent)
        private bool SyncIsInvitee(Invitation inv) => InvitationService.IsInvitee(inv.Email, CurrentUser());

        //a required link that isn't there (ex. a section whose plan wasn't found) - the row can't be added
        private static string? SyncMissingRequired(BaseModel row, IEntityType et)
        {
            foreach (IForeignKey fk in et.GetForeignKeys().Where(fk => fk.IsRequired && fk.Properties.Count == 1))
            {
                PropertyInfo? fkInfo = fk.Properties[0].PropertyInfo;
                object? principal = fk.DependentToPrincipal?.PropertyInfo?.GetValue(row);
                if (principal == null && (fkInfo == null || fkInfo.GetValue(row) is not int id || id <= 0))
                    return fk.Properties[0].Name;
            }
            return null;
        }

        private string SyncSerialize(BaseModel row)
        {
            if (row is Mediafile m)
            {
                Mediafile copy = (Mediafile)m.ShallowCopy();
                copy.AudioUrl = "";
                row = copy;
            }
            return (string)SerializeMethod.MakeGenericMethod(row.GetType()).Invoke(this, [row])!;
        }

        //what the import's rows are saved as: not the client's own fingerprint - its next data-changes pull leaves out
        //its own saves, and it needs these back to swap its offline copies for them
        private const string SyncOrigin = "electron";

        //before every save the import makes: the online rules it shares (joining a team, publishing) set a
        //fingerprint of their own and leave it there
        private void SyncAsOffline() => HttpContext?.SetFP(SyncOrigin);

        //a standard save: changed by the user importing, at the server's time, from SyncOrigin
        private async Task SyncSaveChangesAsync()
        {
            //the database makes a new team's and plan's slug - a recording's folder is built from them
            List<EntityEntry> added = [.. dbContext.ChangeTracker.Entries()
                .Where(e => e.State == EntityState.Added && e.Entity is Organization or Plan)];
            SyncAsOffline();
            _ = await dbContext.SaveChangesAsync();
            //as the copy import does: read them again, or the recordings that follow go in a folder without the slug
            foreach (EntityEntry entry in added)
                await entry.ReloadAsync();
        }

        private async Task SyncSaveAsync(List<string> report)
        {
            await SyncSaveChangesAsync();
            foreach (Mediafile m in syncToPublish)
            {
                try
                {
                    await MediafileDefinition.PublishOnUpdate(mediaService, m);
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Sync import: publishing mediafile {Id} failed", m.Id);
                    report.Add(SyncFailedReport(m, "it couldn't be published"));
                }
            }
            syncToPublish.Clear();
            List<(BaseModel Row, BaseModel? Before)> checks = [.. syncToCheckPublish];
            syncToCheckPublish.Clear();
            bool resave = false;
            foreach ((BaseModel row, BaseModel? before) in checks)
            {
                try
                {
                    if (row is Section section)
                    {
                        //propagating publishes the section's recordings - wait for the rest of the file (its passages
                        //and recordings come later). Propagate stays in PublishTo until then, so a resume still has it.
                        if (SyncPropagates(section))
                            continue;
                        string? publishTo = section.PublishTo;
                        _ = await SyncCheckSectionPublish(section, before as Section ?? new Section());
                        if (section.PublishTo != publishTo) //Propagate is taken out once it's done
                        {
                            section.DateUpdated = DateTime.UtcNow;
                            resave = true;
                        }
                    }
                    else if (row is Bible bible)
                        await SyncPublishBibleTitles(bible);
                    else if (row is Graphic { MediafileId: > 0 } graphic)
                        await SyncPublishTitleAsync(graphic.MediafileId.Value);
                    else if (row is Sharedresource { TitleMediafileId: > 0 } sr)
                        await SyncPublishSharedResourceTitle(sr);
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Sync import: publishing {Type} {Id} failed", row.GetType().Name, row.Id);
                    report.Add(SyncFailedReport(row, "it couldn't be published"));
                }
            }
            if (resave)
                await SyncSaveChangesAsync();
            List<Invitation> invites = [.. syncToInvite];
            syncToInvite.Clear();
            foreach (Invitation inv in invites)
            {
                try
                {
                    inv.Organization ??= dbContext.Organizations.Find(inv.OrganizationId)!;
                    await SendInvitationEmail(inv);
                }
                catch (Exception ex)
                {
                    //as online, the invitation stays - the rest of the sync isn't lost over one email
                    Logger.LogError(ex, "Sync import: invitation {Id} email to {Email} not sent", inv.Id, inv.Email);
                }
            }
        }

        //the client making this request (its x-fp header) - replaceable so tests can be a client
        public string? SyncClientFingerprint { get; set; } = httpContextAccessor.HttpContext?.GetFP();

        //changed on the server since the client last pulled data changes - by anyone but this client. Its own online
        //saves (ex. just before the connection dropped) aren't a conflict: same user and fingerprint, the rule
        //data-changes uses to leave a client's own changes out
        private bool SyncChangedOnline(BaseModel existing, DateTime sourceDate, int currentUser)
        {
            if (!(existing.DateUpdated > sourceDate))
                return false;
            string? fingerprint = SyncClientFingerprint;
            bool ownSave = currentUser > 0 && !string.IsNullOrEmpty(fingerprint)
                && existing.LastModifiedBy == currentUser && existing.LastModifiedOrigin == fingerprint;
            return !ownSave;
        }

        private async Task SyncUpdateAsync(BaseModel existing, ResourceObject ro, ResourceType rt, IEntityType et,
            bool archived, DateTime sourceDate, List<string> report, int currentUser)
        {
            //changed online by someone else since the client last synced: the client's change still wins, but say so
            BaseModel? online = SyncChangedOnline(existing, sourceDate, currentUser) ? (BaseModel)existing.ShallowCopy() : null;
            BaseModel? before = existing is Section ? (BaseModel)existing.ShallowCopy() : null;
            List<string> changed = [];
            if (archived)
            {
                if (existing is IArchive a && !a.Archived)
                {
                    a.Archived = true;
                    changed.Add(nameof(IArchive.Archived));
                }
                else if (existing is Invitation)
                {
                    //invitations aren't archived - an online delete removes it
                    _ = dbContext.Remove(existing);
                    return;
                }
            }
            else if (existing is Invitation inv && !SyncIsInvitee(inv))
            {
                Logger.LogWarning("Sync import: invitation {Id} not changed - only {Email} may change it", inv.Id, inv.Email);
                return;
            }
            else
            {
                SyncApplyAttributes(existing, ro, rt, et, false, changed);
                _ = SyncApplyRelationships(existing, ro, rt, et, changed, false);
                if (existing is Graphic graphic)
                {
                    SyncGraphicResource(graphic, ro, changed, false);
                    if (changed.Contains(nameof(Graphic.Info)))
                        await SyncGraphicImages(graphic);
                }
                if (changed.Count > 0)
                    SyncFixup(existing);
            }
            if (changed.Count == 0)
                return;
            if (online != null)
                report.Add(ChangesReport(Tables.ToType(NormalizeTableName(existing.GetType().Name)), SyncSerialize(online), SyncSerialize(existing)));
            existing.DateUpdated = DateTime.UtcNow;
            SyncAfterUpdate(existing, changed, before);
        }

        //Applies one table's rows from startId. Returns -1 when the table is done, or the index to resume at.
        private async Task<int> SyncTableAsync(string table, Type type, IList<ResourceObject> lst, int startId,
            DateTime sourceDate, List<string> report, DateTime dtBail, ZipArchive archive, bool relink)
        {
            ResourceType rt = _resourceGraph.GetResourceType(type);
            IEntityType et = dbContext.Model.FindEntityType(type)!;
            bool writable = SyncWritableTables.Contains(table);
            if (!writable)
                return -1;
            int currentUser = CurrentUser()?.Id ?? 0;
            if (type == typeof(Mediafile) && !relink)
                lst = SyncSortMediafiles(lst);
            int pending = 0;
            for (int ix = startId; ix < lst.Count; ix++)
            {
                if (DateTime.Now > dtBail && ix > startId) //at least do one
                {
                    await SyncSaveAsync(report);
                    return ix;
                }
                ResourceObject ro = lst[ix];
                BaseModel? existing = SyncFindExisting(type, ro);
                if (relink)
                {
                    if (existing != null && !SyncIsArchived(existing))
                    {
                        BaseModel? before = existing is Section ? (BaseModel)existing.ShallowCopy() : null;
                        List<string> linked = [];
                        SyncRelinkIdAttributes(existing, ro, rt, et, linked);
                        _ = SyncApplyRelationships(existing, ro, rt, et, linked, true);
                        if (existing is Graphic graphic)
                            SyncGraphicResource(graphic, ro, linked, true);
                        if (linked.Count > 0)
                        {
                            existing.DateUpdated = DateTime.UtcNow;
                            if (existing is Section or Bible or Graphic or Sharedresource) //ex. a title recording that came later in the file
                                syncToCheckPublish.Add((existing, before));
                            pending++;
                        }
                    }
                }
                else if (existing != null)
                {
                    //deleted on the server: the client's change to it is dropped
                    if (SyncIsArchived(existing))
                        continue;
                    await SyncUpdateAsync(existing, ro, rt, et, SyncArchivedFlag(ro), sourceDate, report, currentUser);
                    pending++;
                }
                //a server id that isn't there, or a row deleted before it ever reached the server
                else if (!int.TryParse(ro.Id, out _) && !SyncArchivedFlag(ro))
                {
                    BaseModel row = (BaseModel)Activator.CreateInstance(type)!;
                    List<string> changed = [];
                    SyncApplyAttributes(row, ro, rt, et, true, changed);
                    _ = SyncApplyRelationships(row, ro, rt, et, changed, false);
                    if (row is Graphic newGraphic)
                        SyncGraphicResource(newGraphic, ro, changed, false);
                    BaseModel? same = SyncFindEquivalent(row);
                    if (same != null)
                    {
                        if (same is IArchive { Archived: true } a)
                        {
                            a.Archived = false;
                            same.DateUpdated = DateTime.UtcNow;
                        }
                        if (!string.IsNullOrEmpty(ro.Id))
                        {
                            //saved with it, so a resumed import still finds it under the client's id. Another client's
                            //offline id it may have had isn't needed: that client knows the row by its id now.
                            //Two of this file's rows may match one row: each id is also kept for the upload, so a
                            //resume finds the row under either (only the last can be its OfflineId)
                            same.OfflineId = ro.Id;
                            syncRowsByOfflineId[SyncOfflineKey(type, ro.Id)] = same;
                            if (syncAliasKey != "")
                                SaveId(NormalizeTableName(type.Name), ro.Id, same.Id, syncAliasKey, false);
                        }
                        await SyncUpdateAsync(same, ro, rt, et, false, sourceDate, report, currentUser);
                        pending++;
                        continue;
                    }
                    SyncFixup(row);
                    string? missing = SyncMissingRequired(row, et);
                    if (missing != null)
                    {
                        Logger.LogWarning("Sync import: {Table} {Id} not added - its {Field} wasn't found", table, ro.Id, missing);
                        report.Add(SyncRejectedReport(rt, ro.Id, $"its {missing} wasn't found"));
                        continue;
                    }
                    row.OfflineId = ro.Id;
                    row.DateCreated ??= DateTime.UtcNow;
                    row.DateUpdated = DateTime.UtcNow;
                    if (row.LastModifiedBy == null && currentUser > 0)
                        row.LastModifiedBy = currentUser;
                    string? rejected = await SyncBeforeCreateAsync(row, archive);
                    if (rejected != null)
                    {
                        Logger.LogWarning("Sync import: {Table} {Id} not added - {Reason}", table, ro.Id, rejected);
                        report.Add(SyncRejectedReport(rt, ro.Id, rejected));
                        continue;
                    }
                    if (row is Invitation invite)
                    {
                        //not stored, but needed for the email
                        invite.Strings = ro.Attributes?.TryGetValue("strings", out object? strings) == true
                            && strings is JsonElement { ValueKind: JsonValueKind.String } text ? text.GetString() ?? "" : "";
                        syncToInvite.Add(invite); //emailed once it's saved and has an id
                    }
                    if (row is Graphic addGraphic)
                        await SyncGraphicImages(addGraphic);
                    _ = dbContext.Add(row);
                    if (row is Section or Bible)
                        syncToCheckPublish.Add((row, row is Section ? new Section() : null)); //as an online create
                    if (!string.IsNullOrEmpty(ro.Id))
                        syncRowsByOfflineId[SyncOfflineKey(type, ro.Id)] = row;
                    pending++;
                }
                //recordings and invitations are saved one at a time: each one's file is already in S3, or its email is
                //sent as soon as it's saved - so a resumed import never sends it again
                if (pending >= DataChunkSize || (pending > 0 && (type == typeof(Mediafile) || type == typeof(Invitation))))
                {
                    await SyncSaveAsync(report);
                    pending = 0;
                }
            }
            await SyncSaveAsync(report);
            return -1;
        }

        //older versions first, so a new take gets the next version number - a stable order, so a resumed import
        //continues at the same row
        private List<ResourceObject> SyncSortMediafiles(IList<ResourceObject> lst)
        {
            Comparer<Mediafile> comparer = Comparer<Mediafile>.Create(CompareMediafilesByArtifactTypeVersionDate);
            return [.. lst
                .Select(ro => (ro, m: ResourceObjectToResource(ro, new Mediafile())))
                .OrderBy(x => x.m, comparer)
                .Select(x => x.ro)];
        }
    }
}
