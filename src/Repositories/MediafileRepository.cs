using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Resources;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Services;
using SIL.Transcriber.Services.Contracts;
using SIL.Transcriber.Utility;
using static SIL.Transcriber.Utility.EnvironmentHelpers;
using static SIL.Transcriber.Utility.HttpContextHelpers;

namespace SIL.Transcriber.Repositories
{
    public class MediafileRepository(
        IHttpContextAccessor httpContextAccessor,
        ITargetedFields targetedFields,
        AppDbContextResolver _contextResolver,
        IResourceGraph resourceGraph,
        IResourceFactory resourceFactory,
        IEnumerable<IQueryConstraintProvider> constraintProviders,
        ILoggerFactory loggerFactory,
        IResourceDefinitionAccessor resourceDefinitionAccessor,
        CurrentUserRepository currentUserRepository,
        PlanRepository planRepository,
        ProjectRepository projectRepository,
        ArtifactCategoryRepository artifactCategoryRepository,
        IS3Service service,
        ISQSService sqsService
        ) : BaseRepository<Mediafile>(
            targetedFields,
            _contextResolver,
            resourceGraph,
            resourceFactory,
            constraintProviders,
            loggerFactory,
            resourceDefinitionAccessor,
            currentUserRepository
            )
    {
        private const string PUBLISHED_EXTENSION = ".mp3";
        readonly private PlanRepository PlanRepository = planRepository;
        readonly private ProjectRepository ProjectRepository = projectRepository;
        readonly private IS3Service S3service = service;
        readonly private HttpContext? HttpContext = httpContextAccessor.HttpContext;
        readonly private ArtifactCategoryRepository ArtifactCategoryRepository = artifactCategoryRepository;
        readonly private ISQSService SQSservice = sqsService;

        public IQueryable<Mediafile> UsersMediafiles(IQueryable<Mediafile> entities, int project)
        {
            //this gets just the passages I have access to in these projects
            IQueryable<Project> projects = dbContext.Projects.Where(p => p.Id == project);
            return UsersMediafiles(entities, projects);
        }

        //get my Mediafiles in these projects
        public IQueryable<Mediafile> UsersMediafiles(
            IQueryable<Mediafile> entities,
            IQueryable<Project> projects
        )
        {
            //this gets just the passages I have access to in these projects
            IQueryable<Plan> plans = PlanRepository.UsersPlans(dbContext.Plans, projects);
            return UsersMediafiles(entities, plans);
        }

        private static IQueryable<Mediafile> PlansMediafiles(
            IQueryable<Mediafile> entities,
            IQueryable<Plan> plans
        )
        {
            return entities.Join(plans, m => m.PlanId, p => p.Id, (m, p) => m);
        }

        public async Task<IEnumerable<Mediafile>?> WBTUpdate()
        {
            Artifacttype? newAT = dbContext.Artifacttypes.Where(at => at.Typename == "wholebacktranslation").FirstOrDefault();
            if (newAT == null)
                return null;

            // Bulk update in single SQL statement - avoids N+1 updates
            // ExecuteUpdateAsync executes immediately (not deferred to SaveChanges)
            int newATId = newAT.Id;
            await FromCurrentUser()
                .Join(dbContext.Artifacttypes.Where(a => a.Typename == "backtranslation"),
                      m => m.ArtifactTypeId, a => a.Id, (m, a) => m)
                .Where(m => m.SourceSegments == null)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.ArtifactTypeId, newATId)
                            .SetProperty(m => m.DateUpdated, DateTime.UtcNow)
                            .SetProperty(m => m.LastModifiedOrigin, "wbt"));

            // Return updated entities for response
            IEnumerable<Mediafile>? entities = [.. FromCurrentUser()
                .Join(dbContext.Artifacttypes.Where(a => a.Typename == "wholebacktranslation"),
                      m => m.ArtifactTypeId, a => a.Id, (m, a) => m)
                .Where(m => m.SourceSegments == null)];
            return entities;
        }
        private IQueryable<Mediafile> UsersMediafiles(
            IQueryable<Mediafile> entities,
            IQueryable<Plan>? plans = null
        )
        {
            plans ??= PlanRepository.UsersPlans(dbContext.Plans);

            return PlansMediafiles(entities, plans);
        }

        public IQueryable<Mediafile> ProjectsMediafiles(
            IQueryable<Mediafile> entities,
            string idlist
        )
        {
            IQueryable<Project> projects = ProjectRepository.FromIdList(dbContext.Projects, idlist);
            IQueryable<Plan> plans = PlanRepository.ProjectPlans(dbContext.Plans, projects);
            return PlansMediafiles(entities, plans);
        }

        public Mediafile? GetLatestShared(int passageId)
        {
            return GetAll()
                .Where(p => p.PassageId == passageId && p.ReadyToShare && !p.Archived)
                .OrderBy(m => m.VersionNumber)
                .LastOrDefault();
        }
        public Mediafile? GetLatestForPassage(int passageId)
        {
            return GetAll()
                .Where(p => p.PassageId == passageId && !p.Archived)
                .OrderBy(m => m.VersionNumber)
                .LastOrDefault();
        }
        public IEnumerable<Mediafile> PassageReadyToSync(int PassageId, int artifactTypeId = 0)
        {
#pragma warning disable CS8602 // Dereference of a possibly null reference.
            IEnumerable<Mediafile> media =
                artifactTypeId == 0 ?
                    dbContext.Mediafiles
                    .Where(m => m.PassageId == PassageId
                             && m.ArtifactTypeId == null && !m.Archived)
                    .Include(m => m.Passage)
                    .ThenInclude(p => p.Section)
                    .ThenInclude(s => s.Plan)
                    .ThenInclude(p => p.Project)
                    .OrderBy(m => m.VersionNumber)
                :
                    dbContext.Mediafiles
                    .Where(m =>
                            m.PassageId == PassageId
                            && m.ArtifactTypeId == artifactTypeId && !m.Archived)
                    .Include(m => m.Passage)
                    .ThenInclude(p => p.Section)
                    .ThenInclude(s => s.Plan)
                    .ThenInclude(p => p.Project)
                    .ToList()
                    .Where(m => m.ReadyToSync)
                    .OrderBy(m => m.VersionNumber);
#pragma warning restore CS8602 // Dereference of a possibly null reference.

            if (artifactTypeId == 0)
            {
                List<Mediafile> ret = [];
                if (media.Any() && media.Last().ReadyToSync)
                    ret.Add(media.Last());
                return ret;
            }
            return media;
        }


        public IEnumerable<Mediafile> ReadyToSync(int PlanId, int artifactTypeId = 0)
        {
            //this should disqualify media that has a new version that isn't ready...but doesn't (yet)
#pragma warning disable CS8602 // Dereference of a possibly null reference.
            IEnumerable<Mediafile> media = dbContext.Mediafiles
                .Where(m =>
                        m.PlanId == PlanId
                        && (
                            artifactTypeId == 0
                                ? m.ArtifactTypeId == null
                                : m.ArtifactTypeId == artifactTypeId
                        )
                        && m.PassageId != null
                )
                .Include(m => m.Passage)
                .ThenInclude(p => p.Section)
                .ThenInclude(s => s.Plan)
                .ThenInclude(p => p.Project)
                .ToList()
                .Where(m => m.ReadyToSync)
                .OrderBy(m => m.PassageId)
                .ThenBy(m => m.VersionNumber);
#pragma warning restore CS8602 // Dereference of a possibly null reference.
            return media;
        }

        public override IQueryable<Mediafile> FromCurrentUser(
            IQueryable<Mediafile>? entities = null
        )
        {
            return UsersMediafiles(entities ?? GetAll());
        }

        //handles PROJECT_SEARCH_TERM and PROJECT_LIST
        public override IQueryable<Mediafile> FromProjectList(
            IQueryable<Mediafile>? entities,
            string idList
        )
        {
            return ProjectsMediafiles(entities ?? GetAll(), idList);
        }

        public Mediafile? Get(int id)
        {
            return dbContext.MediafilesData.SingleOrDefault(p => p.Id == id);
        }

        public override async Task CreateAsync(
            Mediafile resourceFromRequest,
            Mediafile resourceForDatabase,
            CancellationToken cancellationToken
        )
        {
            //copy the values we set manually in the service CreateAsync
            resourceForDatabase.S3File = resourceFromRequest.S3File;
            resourceForDatabase.AudioUrl = resourceFromRequest.AudioUrl;
            resourceForDatabase.ContentType = resourceFromRequest.ContentType;
            resourceForDatabase.EafUrl = resourceFromRequest.EafUrl;
            await base.CreateAsync(resourceFromRequest, resourceForDatabase, cancellationToken);
        }
        public override async Task UpdateAsync(
                Mediafile resourceFromRequest,
                Mediafile resourceFromDatabase,
                CancellationToken cancellationToken
            )
        {
            //if we have a duration, don't set it back to null
            if ((resourceFromRequest.Duration ?? 0) == 0 && (resourceFromDatabase.Duration ?? 0) != 0)
            {
                //if the duration is 0, then we need to update it
                resourceFromRequest.Duration = resourceFromDatabase.Duration;
            }
            if (resourceFromRequest.ReadyToShare && resourceFromDatabase.PublishTo != resourceFromRequest.PublishTo)
            {
                await Publish(resourceFromRequest, resourceFromRequest.PublishTo ?? "{}");
            }
            await base.UpdateAsync(resourceFromRequest, resourceFromDatabase, cancellationToken);
        }
        private static string PadSeqNum(decimal? seq)
        {
            if (seq == null)
                return "";
            string[]? parts = seq?.ToString().Split(".");
            return parts?[0].PadLeft(3, '0') + (parts?.Length > 1 ? "." + parts[1] : "");
        }
        private string PublishTitlename(Mediafile m, Passage? p, bool pretty)
        {
            string book = p?.Book ?? "";
            string title = book;
            if (!pretty)
                title += $"{PadSeqNum(p?.Section?.Sequencenum)}{PadSeqNum(p?.Sequencenum)}";
            if (title.Length > 0)
                title += pretty ? " " : "_";
            if (p?.StartChapter != null)
            {
                string separator =  pretty ? " " : "_";
                string chapsep = pretty ? ":" : "_";
                string startChap = p.StartChapter?.ToString().PadLeft(3, '0') ?? "";
                string endChap = p.EndChapter?.ToString().PadLeft(3, '0') ?? "";
                string startVerse = p.StartVerse?.ToString().PadLeft(3, '0') ?? "";
                string endVerse = (p.EndVerse ?? p.StartVerse)?.ToString().PadLeft(3, '0') ?? "";
                title = startChap == endChap ?
                    startVerse == endVerse ?
                        $"{title}c{startChap}{chapsep}{startVerse}" :
                        $"{title}c{startChap}{chapsep}{startVerse}-{endVerse}"
                    : $"{title}c{startChap}{chapsep}{startVerse}-c{endChap}{chapsep}{endVerse}";
            }
            else if (p?.Passagetype?.IsNote() ?? false)
            {
                Sharedresource? sr = dbContext.SharedresourcesData.SingleOrDefault(sr => sr.Id == p.SharedResourceId);
                sr ??= dbContext.SharedresourcesData.Where(sr => sr.PassageId == p.Id && !sr.Archived).OrderByDescending(sr => sr.Id).FirstOrDefault();
                title = (sr?.Title ?? "") != ""
                    ? $"{title}NOTE_{FileName.CleanFileName(sr?.Title ?? "")}"
                    : $"{title}{Path.ChangeExtension(m.OriginalFile, PUBLISHED_EXTENSION)}";
            }
            else if (p?.Passagetype?.IsChapterNumber() ?? false)
            {
                title = $"{title}{FileName.CleanFileName(p.Reference ?? Path.ChangeExtension(m.OriginalFile, PUBLISHED_EXTENSION) ?? p.Id.ToString())}";
            }
            else
            {
                Section? s = dbContext.SectionsData.Where(s => s.TitleMediafileId == m.Id && !s.Archived).FirstOrDefault();
                if (s != null)
                {
                    title = $"{title}{FileName.CleanFileName(s.Plan?.Name ?? "")}{PadSeqNum(s.Sequencenum)}{FileName.CleanFileName(s.Name)}";
                }
                else if (m.OriginalFile != null)
                    title = $"{title}{FileName.CleanFileName(Path.ChangeExtension(m.OriginalFile, PUBLISHED_EXTENSION))}";
            }
            return FileName.CleanFileName(title.EndsWith(PUBLISHED_EXTENSION) ? title[..^4] : title);
        }
        private static string PublishFilename(string title, string bibleId)
        {
            string fileName = title;

            if (!fileName.EndsWith(PUBLISHED_EXTENSION))
            {
                fileName = $"{fileName}{PUBLISHED_EXTENSION}";
            }
            return $"{bibleId}/{fileName}";
        }
        private Graphic? LatestGraphic(string resourceType, int resourceId, int? organizationId = null)
        {
            return dbContext.Graphics
                .Where(g => g.ResourceId == resourceId && g.ResourceType == resourceType && !g.Archived
                            && (organizationId == null || g.OrganizationId == organizationId))
                .OrderByDescending(g => g.Id)
                .FirstOrDefault();
        }
        private string PublishGraphic(Mediafile m, Passage? passage, Sharedresource? sr, Plan plan)
        {
            Graphic? graphic = null;
            if (m.PassageId != null)
            {
                graphic = dbContext.Graphics.Where(g => g.ResourceId == m.PassageId && g.ResourceType == "passage" && !g.Archived).OrderByDescending(g => g.Id).FirstOrDefault();
                // Notes: own graphic, then the source passage's graphic (pointer notes), then the note category's graphic, then the section's.
                // sr is either this note's source (sr.PassageId == passage.Id) or the shared note it points to.
                bool isNote = passage?.Passagetype?.IsNote() ?? false;
                if (graphic == null && isNote && sr?.PassageId != null && sr.PassageId != m.PassageId)
                    graphic = LatestGraphic("passage", sr.PassageId.Value);
                if (graphic == null && isNote && sr?.ArtifactCategoryId != null)
                    graphic = LatestGraphic("category", sr.ArtifactCategoryId.Value, plan.Project?.OrganizationId)
                              ?? LatestGraphic("category", sr.ArtifactCategoryId.Value);
                if (graphic == null)
                {
                    int sectionId = passage?.SectionId ?? 0;
                    graphic = dbContext.Graphics.Where(g => g.ResourceId == sectionId && g.ResourceType == "section" && !g.Archived).OrderByDescending(g => g.Id).FirstOrDefault();
                }
            }
            if (graphic == null)
            {
                Section? s = dbContext.SectionsData.Where(s => s.TitleMediafileId == m.Id && !s.Archived).FirstOrDefault();
                if (s != null)
                    graphic = dbContext.Graphics.Where(g => g.ResourceId == s.Id && g.ResourceType == "section" && !g.Archived).OrderByDescending(g => g.Id).FirstOrDefault();
            }
            return GraphicContent(graphic);
        }
        private static string GraphicContent(Graphic? graphic)
        {
            dynamic? json = JsonConvert.DeserializeObject(graphic?.Info ?? "{}");
            return json?["512"]?["content"] ?? "";
        }

        #region Chapter audio
        // Total silence wanted between passages. apm-ffmpeg measures the silence already at the end of one
        // passage and the start of the next, and only pads the difference.
        private const double CHAPTER_GAP_SECONDS = 0.5;

        // The verse timings Mark Verses saved on a passage's media:
        // Segments = [{ name: "Verse", regionInfo: "{ params: {...}, regions: [{ start, end, label }] }" }, ...]
        // regionInfo and regions may each be a JSON string or an object.
        private static (JToken? Params, JArray? Regions) VerseRegions(string? segments)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(segments) || JToken.Parse(segments) is not JArray all)
                    return (null, null);
                JToken? regionInfo = all.FirstOrDefault(s => s is JObject o && o["name"]?.ToString() == "Verse")?["regionInfo"];
                if (regionInfo?.Type == JTokenType.String)
                    regionInfo = JToken.Parse(regionInfo.ToString());
                if (regionInfo is not JObject ri)
                    return (null, null);
                JToken? regions = ri["regions"];
                if (regions?.Type == JTokenType.String)
                    regions = JToken.Parse(regions.ToString());
                return (ri["params"], regions is JArray r && r.Count > 0 ? r : null);
            }
            catch (JsonException)
            {
                return (null, null);
            }
        }

        // Region label for a passage with no verse timings, in Mark Verses style: "1:1", "1:1-5" or "1:28-2:3".
        private static string VerseRangeLabel(Passage p) => p.StartChapter != p.EndChapter && p.EndChapter != null
                ? $"{p.StartChapter}:{p.StartVerse}-{p.EndChapter}:{p.EndVerse}"
                : p.StartVerse == p.EndVerse || p.EndVerse == null
                ? $"{p.StartChapter}:{p.StartVerse}"
                : $"{p.StartChapter}:{p.StartVerse}-{p.EndVerse}";

        private static bool PublishesToAkuo(string? publishTo) =>
            publishTo != null && (publishTo.Contains("Public") || publishTo.Contains("Beta") || publishTo.Contains("OBTHelps"));

        // Chapter-number rows store their chapter in the reference: "CHNUM|12" (sheet) or "CHNUM 12" (PTF / online save).
        private static int? ChnumChapter(Passage p)
        {
            string reference = p.Reference ?? "";
            string[] pipe = reference.Split('|');
            if (pipe.Length > 1 && int.TryParse(pipe[1].Trim(), out int ch) && ch > 0)
                return ch;
            System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(reference, @"^CHNUM\s+(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return match.Success ? int.Parse(match.Groups[1].Value) : p.StartChapter;
        }

        private string PassageLabel(Passage p) =>
            !string.IsNullOrEmpty(p.Reference) ? $"{p.Book} {p.Reference}" : $"{p.Book} {p.StartChapter}:{p.StartVerse}-{p.EndChapter}:{p.EndVerse}";

        /// <summary>
        /// Stitch the ready-to-share audio of every passage in a chapter into one new "chapter" mediafile.
        /// Passages that cross chapters belong to the chapter holding most of their verses (Passage.DestinationChapter),
        /// and are never split. Chapter-number (CHNUM) audio is included when ready, but is never required.
        /// Without force, every scripture passage in the chapter must have ready-to-share audio.
        /// </summary>
        public async Task<ChapterAudioResult> QueueChapterAudio(int planId, string book, int chapter, bool force, bool sectionHeaders = false)
        {
            book = book.Trim().ToUpperInvariant();
            if (!PlanRepository.UsersPlans(dbContext.Plans).Any(p => p.Id == planId))
                throw new ChapterAudioException($"Plan {planId} not found", 404);
            Plan plan = PlanRepository.GetWithProject(planId) ?? throw new ChapterAudioException($"Plan {planId} not found", 404);
            Artifacttype chapterType = dbContext.Artifacttypes.FirstOrDefault(a => a.Typename == "chapter" && !a.Archived)
                ?? throw new ChapterAudioException("The chapter artifact type does not exist", 500);

            List<Passage> candidates = [.. dbContext.PassagesData
                .Where(p => !p.Archived && p.Section != null && !p.Section.Archived && p.Section.PlanId == planId && p.Book == book)
                .Where(p => (p.PassagetypeId == null && (p.StartChapter == chapter || p.EndChapter == chapter))
                            || (p.Passagetype != null && p.Passagetype.Abbrev == "CHNUM"))];

            List<Passage> passages = [.. candidates
                .Where(p => p.PassagetypeId == null ? p.DestinationChapter() == chapter : ChnumChapter(p) == chapter)
                .OrderBy(p => p.Section?.Sequencenum)
                .ThenBy(p => p.Sequencenum)];
            if (!passages.Any(p => p.PassagetypeId == null))
                throw new ChapterAudioException($"No passages for {book} {chapter} in this plan", 404);

            List<int> passageIds = [.. passages.Select(p => p.Id)];
            Dictionary<int, Mediafile> shared = dbContext.Mediafiles
                .Where(m => m.PassageId != null && passageIds.Contains(m.PassageId.Value)
                            && m.ReadyToShare && !m.Archived && m.ArtifactTypeId == null
                            && m.S3File != null && m.S3File != "")
                .AsEnumerable()
                .GroupBy(m => m.PassageId!.Value)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(m => m.VersionNumber ?? 0).First());

            List<string> missing = [.. passages
                .Where(p => p.PassagetypeId == null && !shared.ContainsKey(p.Id))
                .Select(PassageLabel)];
            if (missing.Count > 0 && !force)
                throw new ChapterAudioException($"{missing.Count} passage(s) in {book} {chapter} have no ready to share audio", 400, missing);

            List<(Passage passage, Mediafile media)> included = [.. passages
                .Where(p => shared.ContainsKey(p.Id))
                .Select(p => (p, shared[p.Id]))];
            if (!included.Any(i => i.passage.PassagetypeId == null))
                throw new ChapterAudioException($"No passages in {book} {chapter} have ready to share audio", 400, missing);

            // What gets stitched, in order: each included passage, and with sectionHeaders, each section's header
            // (its title recording) just before that section's first scripture passage in this chapter.
            // A header belongs to the chapter its section starts in, so a section continuing from the previous
            // chapter doesn't repeat its header. Headers are optional: one without audio is skipped, not missing.
            Dictionary<int, (Section section, Mediafile media)> headers = sectionHeaders ? SectionHeaders(included, chapter) : [];
            List<(Mediafile media, Passage? passage, Section? header)> inputs = [];
            foreach ((Passage passage, Mediafile media) in included)
            {
                if (passage.PassagetypeId == null && headers.Remove(passage.SectionId, out (Section section, Mediafile media) header))
                    inputs.Add((header.media, null, header.section));
                inputs.Add((media, passage, null));
            }
            int headerCount = inputs.Count(i => i.header != null);

            // The chapter's transcription: each input's transcription in the same order as the audio, one per line.
            // A section header is a "\s" line (as the burrito text export writes it): its recording's transcription,
            // or the section name when that recording has none. Inputs with no transcription are left out.
            string transcription = string.Join("\n", inputs
                .Select(i => i.header != null
                    ? $"\\s {(string.IsNullOrWhiteSpace(i.media.Transcription) ? i.header.Name : i.media.Transcription).Trim()}"
                    : (i.media.Transcription ?? "").Trim())
                .Where(t => t != "" && t != "\\s"));

            string planFolder = PlanRepository.DirectoryName(plan);
            List<string> inputKeys = [.. inputs.Select(i => $"{i.media.S3Folder?.TrimEnd('/') ?? planFolder}/{i.media.S3File}")];

            string topic = $"{book} {chapter}";
            // every chapter with a storage key counts, archived or not - its audio may exist and must not be overwritten.
            // Only a rejected job (key cleared, never built) gives its version back.
            int version = (dbContext.Mediafiles
                .Where(m => m.PlanId == planId && m.ArtifactTypeId == chapterType.Id && m.Topic == topic
                            && m.S3File != null && m.S3File != "")
                .Max(m => m.VersionNumber) ?? 0) + 1;
            string s3File = $"{book}_c{chapter:000}_chapter_v{version}{PUBLISHED_EXTENSION}";
            List<Mediafile> scriptureMedia = [.. included.Where(i => i.passage.PassagetypeId == null).Select(i => i.media)];
            List<string> performers = [.. scriptureMedia.Select(m => m.PerformedBy ?? "").Where(s => s != "").Distinct()];

            // Publish the chapter (public file in the published bucket) only when no scripture passage is missing.
            Bible? bible = PlanRepository.Bible(plan);
            bool publish = bible != null && missing.Count == 0;
            string title = $"{book}_c{chapter:000}";
            string? publishKey = publish ? PublishFilename(title, bible!.BibleId) : null;

            // resolve the queue before creating anything, so a bad queue setting leaves no orphan mediafile
            string queue = GetVarOrThrow("SIL_TR_PUBLISH_QUEUE");
            string resultQueueUrl;
            try
            {
                resultQueueUrl = await SQSservice.ResolveQueueUrlAsync(queue);
            }
            catch (Exception ex)
            {
                throw new ChapterAudioException($"Publish queue not found: {ex.Message}", 500);
            }

            Mediafile chapterMedia = new()
            {
                PlanId = planId,
                ArtifactTypeId = chapterType.Id,
                VersionNumber = version,
                Topic = topic,
                OriginalFile = s3File,
                S3File = s3File,
                ContentType = "audio/mpeg",
                Languagebcp47 = scriptureMedia[0].Languagebcp47,
                PerformedBy = performers.Count == 1 ? performers[0] : null,
                Transcription = transcription == "" ? null : transcription,
                ReadyToShare = missing.Count == 0,
                PublishTo = !publish ? "{}"
                    : scriptureMedia.Select(m => m.PublishTo).FirstOrDefault(PublishesToAkuo) ?? "{\"Public\": \"true\"}",
                PublishedAs = publishKey,
                LastModifiedOrigin = "chapter",
            };
            dbContext.Mediafiles.Add(chapterMedia);
            await dbContext.SaveChangesAsync();

            Passage first = included.First(i => i.passage.PassagetypeId == null).passage;

            // Timings for each input, in order. apm-ffmpeg shifts them to where each input lands in the chapter.
            // A scripture passage with no verse timings gets one region covering the whole passage;
            // a section header gets one region labeled "s{section number}" (e.g. "s3"); chapter-number audio gets none.
            JToken? timingParams = null;
            var passageTimings = inputs.Select(i =>
            {
                if (i.header != null)
                    return new { regions = (JArray?)null, label = (string?)SectionHeaderLabel(i.header) };
                (JToken? regionParams, JArray? regions) = VerseRegions(i.media.Segments);
                timingParams ??= regionParams;
                return new
                {
                    regions,
                    label = regions == null && i.passage!.PassagetypeId == null ? VerseRangeLabel(i.passage) : null,
                };
            }).ToList();

            var msg = new
            {
                type = "chapter",
                id = chapterMedia.Id,
                inputKeys,
                outputKey = $"{planFolder}/{s3File}",
                gapSeconds = CHAPTER_GAP_SECONDS,
                timing = new { @params = timingParams, passages = passageTimings },
                // apm-ffmpeg sends the chapter's verse timings back here (type "chapterSegments") for apmPublish to save
                resultQueueUrl,
                publish = publish ? new
                {
                    outputKey = publishKey,
                    tags = new
                    {
                        title,
                        artist = chapterMedia.PerformedBy ?? "",
                        album = bible!.BibleName,
                        // chapter cover: the first passage's section graphic, then that passage's own graphic
                        cover = GraphicContent(LatestGraphic("section", first.SectionId) ?? LatestGraphic("passage", first.Id)),
                    }
                } : null,
            };
            string sendResult;
            try
            {
                sendResult = await SQSservice.SendMessageAsync(resultQueueUrl, JsonConvert.SerializeObject(msg), "chapter", $"chapter{chapterMedia.Id}");
            }
            catch (Exception ex)
            {
                // no definite answer from SQS - the job may still have been queued and build the audio, so keep the record
                Logger.LogError(ex, "Chapter audio {id}: queue outcome unknown", chapterMedia.Id);
                throw new ChapterAudioException($"Chapter audio for mediafile {chapterMedia.Id} may not have been queued: {ex.Message}", 502);
            }
            if (sendResult == "error")
            {
                // SQS rejected the job, so no audio will ever be built: don't leave a playable or published record.
                // Remove archives it; clearing its storage key marks it as never built, so the next build may reuse
                // the version (and key) - nothing was written there.
                chapterMedia.ReadyToShare = false;
                chapterMedia.PublishTo = "{}";
                chapterMedia.PublishedAs = null;
                chapterMedia.S3File = null;
                dbContext.Mediafiles.Remove(chapterMedia);
                await dbContext.SaveChangesAsync();
                throw new ChapterAudioException("Failed to queue chapter audio", 500);
            }
            return new ChapterAudioResult(chapterMedia, missing, publish, inputs.Count, headerCount);
        }

        private static string SectionHeaderLabel(Section s) =>
            $"s{s.Sequencenum.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}";

        // Header audio for each section of the included passages whose first scripture passage is in this chapter,
        // keyed by section id. The header is the section's title recording (published with the section).
        private Dictionary<int, (Section section, Mediafile media)> SectionHeaders(
            List<(Passage passage, Mediafile media)> included, int chapter)
        {
            List<int> sectionIds = [.. included.Select(i => i.passage.SectionId).Distinct()];
            List<Section> sections = [.. dbContext.Sections
                .Where(s => sectionIds.Contains(s.Id) && !s.Archived && s.TitleMediafileId != null)];
            List<int> titleIds = [.. sections.Select(s => s.TitleMediafileId!.Value)];
            Dictionary<int, Mediafile> titles = dbContext.Mediafiles
                .Where(m => titleIds.Contains(m.Id) && !m.Archived && m.S3File != null && m.S3File != "")
                .ToDictionary(m => m.Id);
            Dictionary<int, Passage> firstScripture = dbContext.Passages
                .Where(p => sectionIds.Contains(p.SectionId) && !p.Archived && p.PassagetypeId == null)
                .AsEnumerable()
                .GroupBy(p => p.SectionId)
                .ToDictionary(g => g.Key, g => g.OrderBy(p => p.Sequencenum).First());

            Dictionary<int, (Section, Mediafile)> headers = [];
            foreach (Section s in sections)
            {
                if (titles.TryGetValue(s.TitleMediafileId!.Value, out Mediafile? title)
                    && firstScripture.TryGetValue(s.Id, out Passage? first)
                    && first.DestinationChapter() == chapter)
                    headers[s.Id] = (s, title);
            }
            return headers;
        }
        #endregion

        private Sharedresource? GetSharedResource(Passage p)
        {
            Sharedresource? sr = dbContext.SharedresourcesData.SingleOrDefault(sr => sr.Id == p.SharedResourceId); //linked note
            sr ??= dbContext.SharedresourcesData.Where(sr => sr.PassageId == p.Id && !sr.Archived).OrderByDescending(sr => sr.Id).FirstOrDefault(); //source note
            return sr;
        }

        public Sharedresource? CreateSharedResource(Mediafile m, Passage p, Plan plan)
        {
            Artifactcategory? ac = null;
            if (p.Passagetype == null && plan.Project.Projecttype.Name == "Scripture")
                ac = dbContext.ArtifactcategoriesData.SingleOrDefault(ac => !ac.Archived && ac.OrganizationId == null && ac.Categoryname == "scripture");
            Sharedresource sr = new ()
            {
                PassageId = m.PassageId,
                Title = PublishTitlename(m, p, true),
                Description = "",
                Languagebcp47 = $"{plan.Project.LanguageName??""}|{plan.Project.Language}",
                ArtifactCategoryId = ac?.Id,
                Note = p.PassagetypeId != null,
                DateCreated= DateTime.UtcNow,
                DateUpdated= DateTime.UtcNow,
            };
            dbContext.Sharedresources.Add(sr);
            dbContext.SaveChanges();
            Sharedresourcereference srr = new ()
            {
                SharedResourceId = sr.Id,
                Book = p.Book ?? "",
            };
            string verses = "";
            if (p.StartChapter != null)
            {
                srr.Chapter = (int)p.StartChapter;
                if (p.StartChapter == p.EndChapter)
                {
                    for (int ix = p.StartVerse ?? 0; ix <= (p.EndVerse ?? -1); ix++)
                        verses += ix.ToString() + ",";
                    srr.Verses = verses[..^1];
                    dbContext.Sharedresourcereferences.Add(srr);
                }
                else
                {
                    srr.Verses = p.StartVerse?.ToString() ?? "";
                    dbContext.Sharedresourcereferences.Add(srr);
                    Sharedresourcereference srr2 = new ()
                    {
                        SharedResourceId = sr.Id,
                        Book = p.Book ?? "",
                        Chapter = p.EndChapter??0,
                    };
                    for (int ix = 1; ix <= (p.EndVerse ?? -1); ix++)
                        verses += ix.ToString() + ",";
                    srr2.Verses = verses[..^1];
                    dbContext.Sharedresourcereferences.Add(srr2);
                }
            }
            dbContext.SaveChanges();
            return sr;
        }
        private void QueuePublish(Mediafile m, string publishTo, Passage? passage, Bible bible, Sharedresource? sr, Plan plan)
        {
            string title = PublishTitlename(m, passage, false);
            string outputKey = PublishFilename(title, bible.BibleId);
            string inputKey = $"{PlanRepository.DirectoryName(plan)}/{m.S3File ?? ""}";
            Tags tags = new()
            {
                title = title,
                artist = m.PerformedBy ?? "",
                album = bible.BibleName,
                cover = PublishGraphic(m, passage, sr, plan),
            };
            // Build the mediafile message as specified
            var mediaMsg = new
            {
                type = "mediafile",
                id = m.Id,
                publishTo,
                sharedResourceTitle = sr?.Title ?? "",
                akuo = new
                {
                    inputKey,
                    outputKey,
                    tags = new
                    {
                        tags.title,
                        tags.artist,
                        tags.album,
                        tags.cover,
                    }
                },
                passageId = passage?.Id,
                planId = plan.Id,
                languagebcp47 = sr?.Languagebcp47 ?? $"{plan.Project.LanguageName ?? ""}|{plan.Project.Language}",
                sharedResourceId = sr?.Id,
                passage = passage == null ? null : new
                {
                    passagetypeId = passage.PassagetypeId,
                    passagetypeAbbrev = passage.Passagetype?.Abbrev,
                    book = passage.Book,
                    startChapter = passage.StartChapter,
                    endChapter = passage.EndChapter,
                    startVerse = passage.StartVerse,
                    endVerse = passage.EndVerse
                },
                forceFileRefresh=false
            };

            string body = JsonConvert.SerializeObject(mediaMsg);
            string url = GetVarOrThrow("SIL_TR_PUBLISH_QUEUE");
            string sendResult = SQSservice.SendMessage(url, body, "nodup", m.Id.ToString());
            if (sendResult == "error")
                throw new Exception("Failed to enqueue publish message");
        }
        public async Task<Mediafile> Publish(Mediafile m, string publishTo, Bible? bible = null, Sharedresource? sr = null)
        {
            if (publishTo == "{}")
                return m;
            HttpContext?.SetFP("publish");
            Passage? passage = dbContext.PassagesData.SingleOrDefault(p => p.Id == (m.PassageId ?? 0));
            Plan plan = PlanRepository.GetWithProject(m.Plan?.Id ?? m.PlanId) ?? throw new Exception("no plan");
            bible ??= PlanRepository.Bible(plan) ?? throw new Exception("no bible");
            sr ??= passage != null ? GetSharedResource(passage) : null;
            if (sr == null && passage != null &&
                ((passage.Passagetype?.IsNote() ?? false) || (passage.Passagetype is null && PublishAsSharedResource(publishTo))))
                sr = CreateSharedResource(m, passage, plan);

            QueuePublish(m, publishTo, passage, bible, sr, plan);
            m.ReadyToShare = true;
            m.PublishTo = publishTo;
            m.DateUpdated = DateTime.UtcNow;
            // Persist minimal state quickly
            await dbContext.Mediafiles
                .Where(x => x.Id == m.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.ReadyToShare, m.ReadyToShare)
                    .SetProperty(x => x.PublishTo, m.PublishTo)
                    .SetProperty(m => m.DateUpdated, m.DateUpdated)
                    .SetProperty(m => m.LastModifiedOrigin, "publish")
                );


            //Logger.LogInformation("Publish {MediafileId}: finished main work - ReadyToShare={Ready} PublishTo={PublishTo}", m.Id, m.ReadyToShare, m.PublishTo);
            return m;
        }
        public async Task<Mediafile?> PublishTitle(int id, Bible? bible = null, Sharedresource? sr = null)
        {
            return await Publish(id, "{\"Public\": \"true\"}", bible, sr);
        }
        public async Task<Mediafile?> Publish(int id, string publishTo, Bible? bible = null, Sharedresource? sr = null)
        {
            try
            {
                Mediafile? m = dbContext.Mediafiles.Find(id);
                if (m == null)
                    return null;
                HttpContext?.SetFP("publish");
                m = await Publish(m, publishTo, bible, sr);
                return m;
            }
            catch (Exception err)
            {
                // Do not swallow exceptions here; rethrow so callers (controllers) can observe the real error
                Console.WriteLine(err);
                throw;
            }

        }

        public IEnumerable<SimpleResponse> GetFixDuration()
        {
            return dbContext.MediafilesData.Where(m => !m.Archived && (m.ContentType ?? "").StartsWith("audio") &&
                                                    (m.Duration == null || m.Duration == 0))
                                           .OrderBy(m => m.Id)
                                           .Take(500)
                                           .ToList()
                                           .Select(m => new SimpleResponse
                                           {
                                               Id = m.Id,
                                               Message = S3service.SignedUrlForGet(m.S3File ?? "", m.S3Folder ?? PlanRepository.DirectoryName(m.PlanId), m.ContentType ?? "").Message
                                           });
        }
    }
}

namespace SIL.Transcriber.Repositories
{
    public record ChapterAudioResult(Models.Mediafile Mediafile, List<string> Missing, bool Published, int IncludedCount, int SectionHeaderCount);

    public class ChapterAudioException(string message, int statusCode, List<string>? missing = null) : Exception(message)
    {
        public int StatusCode { get; } = statusCode;
        public List<string> Missing { get; } = missing ?? [];
    }
}
