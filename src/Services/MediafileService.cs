using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Middleware;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Repositories;
using JsonApiDotNetCore.Resources;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Repositories;
using SIL.Transcriber.Services.Contracts;
using SIL.Transcriber.Utility;
using SIL.Transcriber.Utility.Extensions;
using System.Net;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml.Linq;
using static SIL.Transcriber.Utility.EnvironmentHelpers;
using static SIL.Transcriber.Utility.ResourceHelpers;

namespace SIL.Transcriber.Services
{
    class Tags
    {
        public string title = "";
        public string artist = "";
        public string album= "";
        public string cover="";
    }
    class Timing
    {
        public float start =  0;
        public string verse = "";
    }
    public class MediafileService(
        IResourceRepositoryAccessor repositoryAccessor,
        IQueryLayerComposer queryLayerComposer,
        IPaginationContext paginationContext,
        IJsonApiOptions options,
        ILoggerFactory loggerFactory,
        IJsonApiRequest request,
        IResourceChangeTracker<Mediafile> resourceChangeTracker,
        IResourceDefinitionAccessor resourceDefinitionAccessor,
        PlanRepository planRepository,
        PassageRepository passageRepository,
        IS3Service service,
        AeroService aeroService,
        MediafileRepository myRepository,
        IHttpContextAccessor httpContextAccessor,
        AppDbContextResolver contextResolver,
        ICurrentUserContext currentUserContext
        ) : BaseArchiveService<Mediafile>(
            repositoryAccessor,
            queryLayerComposer,
            paginationContext,
            options,
            loggerFactory,
            request,
            resourceChangeTracker,
            resourceDefinitionAccessor,
            myRepository
            )
    {
        private IS3Service S3service { get; } = service;
        private AeroService Aeroservice { get; } = aeroService;
        private PlanRepository PlanRepository { get; set; } = planRepository;
        private PassageRepository PassageRepository { get; set; } = passageRepository;
        private MediafileRepository MyRepository { get; set; } = myRepository;
        private readonly AppDbContext dbContext = (AppDbContext)contextResolver.GetContext();
        readonly private HttpContext? HttpContext = httpContextAccessor.HttpContext;
        private readonly ICurrentUserContext CurrentUserContext = currentUserContext;
        private readonly ILoggerFactory LoggerFactory = loggerFactory;
        private readonly IHttpContextAccessor HttpContextAccessor = httpContextAccessor;

        public Mediafile? GetFromFile(int plan, string s3File)
        {
            //IQueryable (not IEnumerable) so the filter runs in sql - as IEnumerable it read the whole mediafiles table
            IQueryable<Mediafile> files = MyRepository.Get(); //bypass user check
            Mediafile? mf = files.FirstOrDefault(p => p.S3File == s3File && p.PlanId == plan && !p.Archived);
            mf?.AudioUrl = GetSignedGetUrl(mf);
            return mf;

        }
        //This has only been tested with resource files.  Their segments are in a different format than other mediafiles
        public Mediafile? GetFromFile(int plan, string s3File, string segments)
        {
            dynamic? s = JsonConvert.DeserializeObject(segments);
            if (s is null or not JArray)
                return GetFromFile(plan, s3File);
            dynamic? start = s[0].regionInfo?[0]?.start;
            dynamic? end = s[0].regionInfo?[0]?.end;
            //filter in sql (see above), then compare segments in memory
            List<Mediafile> resources = [.. MyRepository.Get().Where(p => p.S3File == s3File && p.PlanId == plan && !p.Archived)];
            foreach (Mediafile item in resources)
            {
                if (item.Segments != null)
                {
                    dynamic? i =  JsonConvert.DeserializeObject(item.Segments);
                    if (i is null or not JArray)
                        continue;
                    if (i[0].regionInfo is JArray && i[0].regionInfo[0]?.start == start && i[0].regionInfo[0]?.end == end)
                        return item;
                }
            }
            return null;
        }
        public async Task<IEnumerable<Mediafile>?> WBTUpdate()
        {
            HttpContext?.SetFP("api");
            return await MyRepository.WBTUpdate();
        }

        public string DirectoryName(int plan)
        {
            return PlanRepository.DirectoryName(plan);
        }
        public string DirectoryName(Mediafile entity)
        {
            return entity.S3Folder?.TrimEnd('/') ?? PlanRepository.DirectoryName(entity.Plan?.Id ?? entity.PlanId);
        }

        public string? GetSignedPutUrl(Mediafile mf)
        {
            if (mf.S3File != null)
            {
                S3Response response = S3service.SignedUrlForPut(
                    mf.S3File,
                    DirectoryName(mf),
                    mf.ContentType ?? ""
                );
                return response.Message;
            }
            return null;
        }
        public string? GetSignedGetUrl(Mediafile mf)
        {
            if (mf.S3File != null)
            {
                S3Response response = S3service.SignedUrlForGet(
                    mf.S3File,
                    DirectoryName(mf),
                    mf.ContentType ?? ""
                );
                return response.Message;
            }
            return null;
        }
        public IEnumerable<SimpleResponse> GetFixDuration()
        {
            return MyRepository.GetFixDuration()
                                           .ToList()
                                           .Select(m => new SimpleResponse
                                           {
                                               Id = m.Id,
                                               Message = GetSignedGetUrl(m) ?? ""
                                           });
        }

        public async Task<string> GetNewFileNameAsync(Mediafile mf, string suffix = "")
        {
            return await S3service.GetFilename(DirectoryName(mf), mf.OriginalFile ?? "", (mf.S3Folder ?? "") != "" || mf.SourceMedia != null, suffix);
        }

        public IEnumerable<Mediafile> ReadyToSync(int PlanId, int artifactTypeId)
        {
            return MyRepository.ReadyToSync(PlanId, artifactTypeId);
        }
        public IEnumerable<Mediafile> PassageReadyToSync(int PassageId, int artifactTypeId)
        {
            return MyRepository.PassageReadyToSync(PassageId, artifactTypeId);
        }

        public Mediafile? GetFileSignedUrl(int id)
        {
            Mediafile? mf = MyRepository.Get(id);
            if (mf == null)
                return null;
            if (mf.ResourcePassageId != null)
            {
                Mediafile? res = MyRepository.GetLatestShared((int)mf.ResourcePassageId);
                if (res != null && res.S3File != null)
                    mf.AudioUrl = GetSignedGetUrl(res);
            }
            else
            {
                mf.AudioUrl = GetSignedGetUrl(mf);
            }
            //_ = await UpdateAsync(id, mf, new CancellationToken());
            return mf;
        }
        public async Task<S3Response> GetFolder(int id)
        {
            Mediafile? mf = MyRepository.Get(id);
            if (mf == null || mf.S3File == null)
            {
                return new S3Response { Message = "", Status = HttpStatusCode.NotFound };
            }
            Plan? plan = PlanRepository.GetWithProject(mf.PlanId);
            string folder = mf.S3Folder ?? PlanRepository.DirectoryName(plan);
            return new S3Response
            {
                Message = folder,
                Status = HttpStatusCode.OK
            };
        }
        public async Task<S3Response> GetFile(int id)
        {
            Mediafile? mf = MyRepository.Get(id);
            if (mf == null || mf.S3File == null)
            {
                return new S3Response { Message = "", Status = HttpStatusCode.NotFound };
            }
            Plan? plan = PlanRepository.GetWithProject(mf.PlanId);
            string folder = mf.S3Folder ?? PlanRepository.DirectoryName(plan);
            if (
                mf.S3File.Length == 0
                || !(await S3service.FileExistsAsync(mf.S3File, folder))
            )
                return new S3Response
                {
                    Message = mf.S3File.Length > 0 ? mf.S3File : "",
                    Status = HttpStatusCode.NotFound
                };

            S3Response response = await S3service.ReadObjectDataAsync(
                mf.S3File ?? "",
                PlanRepository.DirectoryName(plan)
            );
            response.Message = mf.OriginalFile ?? "";
            return response;
        }

        public async Task<S3Response> DeleteFile(int id)
        {
            //delete the s3 file
            Mediafile? mf = MyRepository.Get(id);
            if (mf == null || mf.S3File == null)
            {
                return new S3Response { Message = "", Status = HttpStatusCode.NotFound };
            }
            S3Response response = await S3service.RemoveFile(mf.S3File, DirectoryName(mf));
            return response;
        }
        public async Task<string> MakePublic(Mediafile? mf)
        {
            if (mf == null || mf.S3File == null)
            {
                return "";
            }
            S3Response response = await S3service.MakePublic(mf.S3File, DirectoryName(mf));
            return response.Message;
        }
        private AppDbContext GetMyOwnContext()
        {
            DbContextOptions<AppDbContext> options =
                    new DbContextOptionsBuilder<AppDbContext>()
                    .UseNpgsql(GetVarOrDefault("SIL_TR_CONNECTIONSTRING", ""))
                    .Options;
            return new AppDbContext(options,
                                   CurrentUserContext,
                                   HttpContextAccessor, LoggerFactory);
        }
        private async Task<Mediafile> Reload(Mediafile m, AppDbContext? context = null)
        {
            context ??= GetMyOwnContext();
            await context.Entry(m).ReloadAsync();
            return context.Entry(m).Entity;
        }
        public async Task<string> MakePublic(int id)
        {
            Mediafile? m = MyRepository.Get(id);
            if (m != null && m.S3File == null)
            {
                m = await Reload(m);
            }
            return await MakePublic(m);
        }
        //this is not called from within apm.  This is a testing/fixing method.
        public async Task<Mediafile?> PublishM(int id)
        {
            return await Publish(id, PublishDestinations.Public);
        }
        public async Task<Mediafile?> Publish(Mediafile m, string publishTo)
        {
            return await MyRepository.Publish(m, publishTo);
        }
        public async Task<Mediafile?> Publish(int id, string publishTo)
        {
            return await MyRepository.Publish(id, publishTo);
        }
        public Task<ChapterAudioResult> QueueChapterAudio(int planId, string book, int chapter, bool force)
        {
            return MyRepository.QueueChapterAudio(planId, book, chapter, force);
        }
        public Mediafile? GetLatest(int passageId)
        {
            return dbContext.MediafilesData
                .Where(mf => mf.PassageId == passageId && !mf.Archived)
                .OrderByDescending(mf => mf.VersionNumber)
                .FirstOrDefault();
        }
        public Mediafile? GetLatest(int passageId, int? typeId)
        {
            return dbContext.MediafilesData
                .Where(mf => mf.PassageId == passageId && mf.ArtifactTypeId == typeId && !mf.Archived)
                .OrderByDescending(mf => mf.VersionNumber)
                .FirstOrDefault();
        }

        public string EAF(Mediafile mf)
        {
            string eaf = "";
            if (!string.IsNullOrEmpty(mf.Transcription))
            {
                //get the project language
                Plan? plan = PlanRepository.GetWithProject(mf.PlanId);
                string lang = !string.IsNullOrEmpty(plan?.Project.Language)
                    ? plan.Project.Language
                    : "en";
                string pattern = "([0-9]{1,2}:[0-9]{2}(:[0-9]{2})?)";

                eaf = LoadResource("EafTemplate.xml");
                XElement eafContent = XElement.Parse(eaf);
                //var sDebug = TraverseNodes(eafContent, 1);
                XElement elem;
#pragma warning disable CS8602 // Dereference of a possibly null reference.
                eafContent.Attribute("DATE").Value = DateTime.Now.ToUniversalTime().ToString();
                eafContent.GetElement("TIER").Attribute("DEFAULT_LOCALE").Value = lang;
                eafContent.GetElement("LOCALE").Attribute("LANGUAGE_CODE").Value = lang;
                eafContent.GetElement("HEADER").Attribute("MEDIA_FILE").Value = mf.S3File ?? "";
                eafContent.GetElement("MEDIA_DESCRIPTOR").Attribute("MEDIA_URL").Value =
                    mf.S3File ?? "";
                eafContent.GetElement("MEDIA_DESCRIPTOR").Attribute("MIME_TYPE").Value =
                    mf.ContentType ?? "";
                elem = eafContent.GetElementsWithAttribute("TIME_SLOT", "ts2").First();
                elem.Attribute("TIME_VALUE").Value = (mf.Duration ?? 0 * 1000).ToString();
                eafContent.GetElement("ANNOTATION_VALUE").Value = Regex.Replace(
                    HttpUtility.HtmlEncode(mf.Transcription),
                    pattern,
                    ""
                ); //TEST THE REGEX
                eaf = eafContent.ToString();
#pragma warning restore CS8602 // Dereference of a possibly null reference.
            }

            return eaf;
        }

        public async Task<Mediafile?> UpdateFileInfoAsync(int id, long filesize, decimal duration)
        {
            //where did you go?
            Mediafile? p = MyRepository.Get(id);
            if (p == null)
                return null;
            p.Filesize = filesize;
            p.Duration = (int)duration;
            _ = await base.UpdateArchivedAsync(id, p, new CancellationToken());
            return p;
        }
        //the only places a linked recording's file is fetched from: the url comes from the client (or a sync file),
        //so anywhere else is refused rather than letting a user make the server fetch internal or arbitrary addresses
        //FaithBridge AI audio: its api hands back signed urls on its own S3 bucket
        public static readonly string[] LinkHosts = ["faithbridge-media.s3.amazonaws.com", "faithbridge.multilingualai.com"];
        public const long MaxLinkBytes = 200L * 1024 * 1024;
        private const int MaxLinkRedirects = 5;
        //replaceable so tests can answer the requests
        public HttpMessageHandler? LinkHandler { get; set; }
        //the whole fetch, the file included - inside the API's 29 seconds, with time left to save it
        public TimeSpan LinkTimeout { get; set; } = TimeSpan.FromSeconds(20);

        public static bool IsAllowedLink(Uri? uri) =>
            uri is { IsAbsoluteUri: true } && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo)
            && LinkHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase);

        //copies the linked file into S3 - redirects are followed only to allowed hosts, and the size and time are capped
        private async Task<string> LinkToS3(string url, string folder)
        {
            using CancellationTokenSource deadline = new(LinkTimeout);
            try
            {
                return await LinkToS3(url, folder, deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new LinkNotAllowedException(url, "it took too long to fetch");
            }
            catch (HttpRequestException)
            {
                //its message may hold the url - a signed url grants access to the file
                throw new LinkNotAllowedException(url, "its server couldn't be reached");
            }
        }

        private async Task<string> LinkToS3(string url, string folder, CancellationToken cancel)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !IsAllowedLink(uri))
                throw new LinkNotAllowedException(url, "its host isn't one recordings are fetched from");
            string fileName = Path.GetFileName(uri.LocalPath);
            using HttpClient client = new(LinkHandler ?? new HttpClientHandler { AllowAutoRedirect = false }, LinkHandler == null)
            {
                Timeout = Timeout.InfiniteTimeSpan //the deadline covers it
            };
            for (int redirects = 0; ; redirects++)
            {
                using HttpResponseMessage response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location != null)
                {
                    Uri next = new(uri, response.Headers.Location);
                    if (redirects >= MaxLinkRedirects || !IsAllowedLink(next))
                        throw new LinkNotAllowedException(url, "it redirects somewhere recordings aren't fetched from");
                    uri = next;
                    continue;
                }
                //ex. 403 for an expired signed url
                if (!response.IsSuccessStatusCode)
                    throw new LinkNotAllowedException(url, $"its server answered {(int)response.StatusCode}");
                if (response.Content.Headers.ContentLength > MaxLinkBytes)
                    throw new LinkNotAllowedException(url, "the file is too large");
                using Stream responseStream = await response.Content.ReadAsStreamAsync(cancel);
                using MemoryStream tempFile = new();
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await responseStream.ReadAsync(buffer, cancel)) > 0)
                {
                    if (tempFile.Length + read > MaxLinkBytes)
                        throw new LinkNotAllowedException(url, "the file is too large");
                    tempFile.Write(buffer, 0, read);
                }
                tempFile.Seek(0, SeekOrigin.Begin);
                S3Response s3 = await S3service.UploadFileAsync(tempFile, true, fileName, folder);
                return s3.Status == HttpStatusCode.OK ? s3.Message : throw new Exception($"Error uploading to S3: {s3.Message}");
            }
        }
        //a recording whose file is at a url (FaithBridge AI audio) is copied into the plan's folder - online, and
        //from a sync file. false: it isn't one. LinkNotAllowedException: the url isn't one we fetch
        public async Task<bool> FetchS3LinkAsync(Mediafile resource)
        {
            if (!(resource.ContentType?.Contains("s3link") ?? false))
                return false;
            resource.S3File = await LinkToS3(resource.OriginalFile ?? "", DirectoryName(resource));
            resource.EafUrl = "Generated By AI";
            resource.ContentType = resource.ContentType[..^"/s3Link".Length]; //remove the s3Link from end
            return true;
        }

        public override async Task<Mediafile?> CreateAsync(
            Mediafile resource,
            CancellationToken cancellationToken
        )
        {
            //idempotent on (PlanId, OfflineId): a client retrying a POST whose response was lost
            //gets the row it already created (same rule as the ITF import in OfflineDataService)
            int planId = resource.Plan?.Id ?? resource.PlanId;
            Mediafile? existing = FindByOfflineId(planId, resource.OfflineId);
            if (existing != null)
                return WithFreshAudioUrl(existing);
            //do this here because we know how to do it here...
            //but then capture it in the repository before it gets lost
            if (!resource.ContentType?.StartsWith("text") ?? true)
            {
                if (await FetchS3LinkAsync(resource))
                { }
                else if (string.IsNullOrEmpty(resource.S3File))
                {
                    resource.S3File = GetNewFileNameAsync(resource).Result;
                }
                resource.AudioUrl = GetSignedPutUrl(resource);
            }
            Mediafile? created = await base.CreateAsync(resource, cancellationToken);
            //overlapping retries can both miss the check above and both insert.
            //Tie-break after insert: the lowest live id wins; a later row archives itself and returns the winner.
            //(If the lower id commits after the higher one already returned, both stay live - rare, and no audio is lost.)
            if (created != null && !created.Archived)
            {
                Mediafile? winner = FindByOfflineId(planId, resource.OfflineId);
                if (winner != null && winner.Id < created.Id)
                {
                    Mediafile? mine = dbContext.Mediafiles.Find(created.Id);
                    if (mine != null)
                    {
                        _ = dbContext.Mediafiles.Remove(mine); //AppDbContext turns this into Archived = true
                        _ = await dbContext.SaveChangesAsync(cancellationToken);
                    }
                    return WithFreshAudioUrl(winner);
                }
            }
            return created;
        }
        //lowest-id live row for (plan, offlineId); null/empty offlineId never matches
        private Mediafile? FindByOfflineId(int planId, string? offlineId)
        {
            //Get() is IQueryable, so this runs in sql as a WHERE ... ORDER BY id LIMIT 1 rather than loading every mediafile
            return string.IsNullOrEmpty(offlineId)
                ? null
                : MyRepository.Get()
                    .Where(x => x.PlanId == planId && x.OfflineId == offlineId && !x.Archived) //bypass user check
                    .OrderBy(x => x.Id)
                    .FirstOrDefault();
        }
        public async Task<Mediafile?> GetFreshPut(int id)
        {
            Mediafile? mf = MyRepository.Get(id);
            return mf == null ? null : WithFreshAudioUrl(mf);
        }
        //a retrying client likely never uploaded the file, so give it a fresh signed PUT url
        private Mediafile WithFreshAudioUrl(Mediafile mf)
        {
            if (!mf.ContentType?.StartsWith("text") ?? true)
                mf.AudioUrl = GetSignedPutUrl(mf);
            return mf;
        }
        #region AI
        private async Task SaveTasks(Mediafile[] mfs, string taskName, string[] taskIds)
        {
            if (mfs.Length != taskIds.Length)
                throw new Exception($"Save Tasks mediafiles {mfs.Length} tasks {taskIds.Length}");
            for (int cnt = 0; cnt < mfs.Length; cnt++)
            {
                await SaveTask(mfs[cnt], taskName, taskIds[cnt]);
            }
        }
        private async Task UpdateSegments(Mediafile mf, string title, JObject segment, JObject ri, JArray regions)
        {
            dynamic? segments = JsonConvert.DeserializeObject(mf.Segments??"{}");
            JArray newsegments = [];

            if (segments is not JArray)
            {
                newsegments.Add(segment);
            }
            else
            {
                //deserialize everything
                foreach (dynamic? seg in segments)
                {
                    dynamic? regionInfo = seg.regionInfo;
                    if (regionInfo.Type == JTokenType.String)
                    {
                        regionInfo = JsonConvert.DeserializeObject(regionInfo.ToString());
                        seg.regionInfo = regionInfo;
                    }
                    if (regionInfo != null)
                    {
                        dynamic? newregions = regionInfo.regions;
                        if (newregions?.Type == JTokenType.String)
                        {
                            regionInfo.regions = JsonConvert.DeserializeObject(newregions?.ToString());
                        }
                    }
                    newsegments.Add(seg);
                }
                List<JToken> oldtasks = [.. newsegments.Where(x => x is JObject j && j.ContainsKey("name") && j["name"]?.Value<string>() == title)];
                if (oldtasks.Count > 0)
                {
                    dynamic oldtask = oldtasks.First();
                    dynamic? oldri = oldtask.regionInfo;
                    if (oldri == null)
                        oldtask.regionInfo = ri;
                    else
                        oldri.regions = regions;
                }
                else
                {
                    (newsegments).Add(segment);
                }
            }
            mf.Segments = JsonConvert.SerializeObject(newsegments);
            await UpdateAsync(mf.Id, mf, new CancellationToken());
        }
        private async Task SaveTasks(Mediafile mf, string taskName, List<Timing> times, string[] taskIds)
        {
            if (times.Count != taskIds.Length)
                throw new Exception($"Save Tasks times {times.Count} tasks {taskIds.Length}");
            string title = taskName+"Task";
            List<JObject> regions = [];
            int cnt = 0;
            foreach (Timing timing in times)
            {
                regions.Add(new(new JProperty("start", timing.start), new JProperty("end", 0), new JProperty("label", $"{taskIds[cnt++]}|{timing.verse}")));
            }
            JObject ri = new(new JProperty("regions", regions));
            JObject segment = new(new JProperty("name", title), new JProperty("regionInfo", ri));
            await UpdateSegments(mf, title, segment, ri, [.. regions]);
        }
        private static List<Timing>? GetVerseTiming(Mediafile mf)
        {
            dynamic? segments = JsonConvert.DeserializeObject(mf.Segments??"{}");
            if (segments is null or not JArray)
                return null;
            dynamic? verse = ((JArray)segments).Where(x => x is JObject j && j.ContainsKey("name") && j["name"]?.Value<string>() == "Verse").ToList().FirstOrDefault();
            if (verse != null)
            {
                dynamic? ri = verse.regionInfo;
                if (ri.Type == JTokenType.String)
                    ri = JsonConvert.DeserializeObject(ri.ToString());
                dynamic? regions = ri?.regions;
                if (regions == null)
                    return null;
                if (regions.Type == JTokenType.String)
                    regions = JsonConvert.DeserializeObject(regions.ToString());
                //array of {start,end,label}
                List<Timing> timing = [];
                if (regions is JArray)
                {
                    foreach (dynamic region in regions)
                    {
                        string s = region.label.Value.ToString();
                        string[] parts = s.Split(':');
                        string v = parts.Length > 1 ? parts[1] : parts[0];
                        timing.Add(new Timing() { start = (float)region.start.Value, verse = v });
                    }
                    return timing;
                }
            }
            return null;
        }
        private async Task SaveTask(Mediafile mf, string taskName, string id)
        {
            string title = taskName+"Task";
            //string str = $"{{\"{title}\":\"{id}\"}}";
            JObject newtask = new(new JProperty("start", 0), new JProperty("end", 0), new JProperty("label", id));
            JArray regions = [newtask];
            JObject ri = new(new JProperty("regions", regions));
            JObject segment = new(new JProperty("name", title), new JProperty("regionInfo", ri));
            await UpdateSegments(mf, title, segment, ri, regions);
        }
        public async Task<Mediafile?> Transcription(int id, string iso, bool romanize, string? method, bool phonetic = false)
        {
            Mediafile? mf = GetFileSignedUrl(id);
            if (mf?.AudioUrl == null)
                return null;
            bool testBatch = false;
            if (testBatch)
            {
                string[] filesurls = [mf.AudioUrl,mf.AudioUrl];
                string[] tasks = await Aeroservice.TranscriptionNew(filesurls, iso, romanize, phonetic, method) ?? throw new Exception("Transcription failed to start");
                await SaveTasks([mf, mf], "TR", tasks);
            }
            else
            {
                //see if I have verse timing info
                List<Timing>? timing = GetVerseTiming(mf);
                float[]? times = null;
                if (timing != null)
                    times = [.. timing.Select(t => t.start)];
                string[]? tasks = await Aeroservice.TranscriptionNew([mf.AudioUrl], iso, romanize, phonetic,method, times) ?? throw new Exception("Transcription failed to start");
                if (tasks == null || tasks.Length == 0)
                    return mf;
                bool fakeIt = false;
                if (tasks.Length == 1)
                {
                    if (timing == null || !fakeIt)
                        await SaveTask(mf, "TR", tasks.First());
                    else
                    {
                        string[] otherTasks = ["84db7cd4-1ff6-4f1d-aa61-98fe82ab29e1", "6b73c406-e783-42d6-ac5a-e2b1bb3cd1b9", "993c1da0-344a-4079-bc48-43b878b945e4", "747214d4-38fb-4b4b-a2e7-1006d8ab5f88","84db7cd4-1ff6-4f1d-aa61-98fe82ab29e1", "6b73c406-e783-42d6-ac5a-e2b1bb3cd1b9", "993c1da0-344a-4079-bc48-43b878b945e4", "747214d4-38fb-4b4b-a2e7-1006d8ab5f88"];
                        List<string> fakeTasks = [tasks.First()];
                        for (int ix = 1; ix < timing.Count; ix++)
                        {
                            fakeTasks.Add(otherTasks[ix - 1]);
                        }
                        await SaveTasks(mf, "TR", timing, [.. fakeTasks]);
                    }
                }
                else
                {
                    if (timing != null)
                        await SaveTasks(mf, "TR", timing, tasks);
                    else
                        await SaveTask(mf, "TR", tasks.First());
                }
            }
            return mf;
        }
        public async Task<Mediafile?> TranscriptionStatus(int id, string taskId, bool phonetic = false)
        {
            //get a status...if done create a mediafile and return the new id
            TranscriptionResponse? result = await Aeroservice.TranscriptionResult(taskId, phonetic);
            if (result != null)
            {
                Mediafile mf = MyRepository.Get(id) ?? throw new Exception("Mediafile not found");
                mf.Transcription = result.Transcription;
                return mf;
            }
            return null;
        }

        #endregion
    }
}
