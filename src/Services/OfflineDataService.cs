using Amazon.Lambda.Core;
using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Resources;
using JsonApiDotNetCore.Resources.Annotations;
using JsonApiDotNetCore.Serialization.Objects;
using JsonApiDotNetCore.Serialization.Response;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Newtonsoft.Json.Linq;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Repositories;
using SIL.Transcriber.Serializers;
using SIL.Transcriber.Services.Contracts;
using SIL.Transcriber.Utility;
using SIL.Transcriber.Utility.Extensions;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using static SIL.Transcriber.Utility.ResourceHelpers;
using IdMap = System.Collections.Generic.Dictionary<string, int>;

namespace SIL.Transcriber.Services
{
    public class OfflineDataService(
        AppDbContextResolver contextResolver,
        MediafileService MediaService,
        CurrentUserRepository currentUserRepository,
        IS3Service service,
        ISQSService sqsService,
        ILoggerFactory loggerFactory,
        IResourceGraph resourceGraph,
        IResourceDefinitionAccessor resourceDefinitionAccessor,
        IMetaBuilder metaBuilder,
        IJsonApiOptions options,
        IHttpContextAccessor httpContextAccessor

        ) : IOfflineDataService
    {
        protected readonly AppDbContext dbContext = (AppDbContext)contextResolver.GetContext();
        protected readonly MediafileService mediaService = MediaService;
        protected CurrentUserRepository CurrentUserRepository { get; } = currentUserRepository;

        readonly private IS3Service _S3Service = service;
        readonly private ISQSService _SQSService = sqsService;
        private const string ImportFolder = "imports";
        private const string ExportFolder = "exports";
        private const int MediafileChunkSize = 50;
        private const int DataChunkSize = 100;
        //API Gateway/lambda hard limit is 29s; keep this much time free for the final SaveChanges + response
        private const int LambdaReserveSeconds = 7;


        protected ILogger<OfflineDataService> Logger { get; set; } = loggerFactory.CreateLogger<OfflineDataService>();

        private readonly IResourceGraph _resourceGraph = resourceGraph;
        private readonly IResourceDefinitionAccessor _resourceDefinitionAccessor = resourceDefinitionAccessor;
        private readonly IMetaBuilder _metaBuilder = metaBuilder;
        private readonly IJsonApiOptions _options = options;
        readonly private HttpContext? HttpContext = httpContextAccessor.HttpContext;

        private readonly Dictionary<string,char> TableOrder = new()
        {
            {Tables.Users,'A'},
            {Tables.ActivityStates,'B'},
            {Tables.Integrations,'B'},
            {Tables.Organizations,'B'},
            {Tables.PassageTypes,'B'},
            {Tables.PlanTypes,'B'},
            {Tables.ProjectTypes,'B'},
            {Tables.Roles,'B'},
            {Tables.WorkflowSteps,'B'},
            {Tables.ArtifactCategorys,'C'},
            {Tables.ArtifactTypes,'C'},
            {Tables.Groups,'C'},
            {Tables.OrganizationMemberships,'C'},
            {Tables.OrganizationSchemes,'C'},
            {Tables.OrganizationSchemeSteps,'D'},
            {Tables.OrgKeyTerms,'C'},
            {Tables.OrgWorkflowSteps,'C'},
            {Tables.GroupMemberships,'D'},
            {Tables.Projects,'D'},
            {Tables.Invitations,'D'},
            {Tables.Plans, 'E'},
            {Tables.ProjectIntegrations,'E'},
            {Tables.Sections,'F'},
            {Tables.Passages,'G'},
            {Tables.Mediafiles,'H'},
            {Tables.Mediareplacements,'I'},
            {Tables.OrgKeyTermReferences,'H'},
            {Tables.PassageStateChanges,'H'},
            {Tables.Bibles, 'I' }, //because it has mediafiles in it
            {Tables.OrgKeyTermTargets,'I'},
            {Tables.SectionResources,'I'},
            {Tables.Discussions,'I'},
            {Tables.IntellectualPropertys,'I'},
            {Tables.SharedResources, 'I' },
            {Tables.OrganizationBibles, 'I' },
            {Tables.Graphics, 'I' },
            {Tables.Comments,'J'},
            {Tables.SectionResourceUsers,'J'},
            {Tables.SharedResourceReferences, 'J' }

        };
        IdMap? MediafileMap = null;
        //longest single mediafile copy (S3 + db) seen this request - used to avoid starting one we can't finish
        TimeSpan SlowestMediaCopy = TimeSpan.Zero;
        IdMap? UserMap = null;
        private readonly Dictionary<string, IdMap> MappedIdCache = [];

        private User? CurrentUser()
        {
            return CurrentUserRepository.GetCurrentUser();
        }

        private static void WriteEntry(ZipArchiveEntry entry, string contents)
        {
            using StreamWriter sw = new (entry.Open());
            sw.WriteLine(contents);
        }

        private static DateTime AddCheckEntry(ZipArchive zipArchive, int version)
        {
            ZipArchiveEntry entry = zipArchive.CreateEntry(
                "SILTranscriber",
                CompressionLevel.Fastest
            );
            DateTime dt = DateTime.UtcNow;
            WriteEntry(entry, dt.ToString("o"));
            entry = zipArchive.CreateEntry("Version", CompressionLevel.Fastest);
            WriteEntry(entry, version.ToString());
            return dt;
        }

        private string ToJson<TResource>(IEnumerable<TResource> resources)
            where TResource : class, IIdentifiable
        {
            string? withIncludes =
            SerializerHelpers.ResourceListToJson<TResource>(
                resources,
                _resourceGraph,
                _options,
                _resourceDefinitionAccessor,
                _metaBuilder
            );
            if (withIncludes.Contains("included"))
            {
                dynamic tmp = JObject.Parse(withIncludes);
                tmp.Remove("included");
                return tmp.ToString();
            }
            return withIncludes;
        }

        private void AddJsonEntry<TResource>(
            ZipArchive zipArchive,
            string table,
            List<TResource> list
        ) where TResource : class, IIdentifiable
        {
            ZipArchiveEntry entry = zipArchive.CreateEntry(
                "data/" + TableOrder.GetValueOrDefault(table, 'Z') + "_" + table + ".json",
                CompressionLevel.SmallestSize
            );
            WriteEntry(entry, ToJson(list));
        }

        private static void AddEafEntry(ZipArchive zipArchive, string name, string eafXML)
        {
            if (!string.IsNullOrEmpty(eafXML))
            {
                ZipArchiveEntry entry = zipArchive.CreateEntry(
                    "media/" + Path.ChangeExtension(name, ".eaf"),
                    CompressionLevel.Optimal
                );
                WriteEntry(entry, eafXML);
            }
        }

        private static bool AddStreamEntry(
            ZipArchive zipArchive,
            Stream fileStream,
            string dir,
            string newName
        )
        {
            if (fileStream != null)
            {
                ZipArchiveEntry entry = zipArchive.CreateEntry(
                    dir + newName,
                    CompressionLevel.Optimal
                );
                using Stream zipEntryStream = entry.Open();
                //Copy the attachment stream to the zip entry stream
                fileStream.CopyTo(zipEntryStream);
                return true;
            }
            return false;
        }

        private static bool AddStreamEntry(
            ZipArchive zipArchive,
            string url,
            string dir,
            string newName
        )
        {
            Stream? s = GetStreamFromUrlAsync(url).Result;
            return s != null && AddStreamEntry(zipArchive, s, dir, newName);
        }

        //one shared client; a dead avatar/logo url must not stall an export for the default 100s
        private static readonly HttpClient ExportHttpClient = new() { Timeout = TimeSpan.FromSeconds(10) };
        private static async Task<Stream?> GetStreamFromUrlAsync(string url)
        {
            try
            {
                using HttpResponseMessage response = await ExportHttpClient.GetAsync(
                    url,
                    HttpCompletionOption.ResponseHeadersRead
                );
                if (!response.IsSuccessStatusCode)
                    return null;
                using Stream streamToReadFrom = await response.Content.ReadAsStreamAsync();
                MemoryStream mem = new ();
                await streamToReadFrom.CopyToAsync(mem);
                mem.Position = 0;
                return mem;
            }
            catch
            {
                return null;
            }
        }

        private static void AddOrgLogos(ZipArchive zipArchive, List<Organization> orgs)
        {
            orgs.ForEach(o => {
                if (!string.IsNullOrEmpty(o.LogoUrl))
                {
                    _ = AddStreamEntry(zipArchive, o.LogoUrl, "logos/", o.Slug + ".png");
                    //    o.LogoUrl = "logos/" + o.Slug + ".png";
                    //else
                    //    o.LogoUrl = null;
                }
            });
        }

        private static void AddUserAvatars(ZipArchive zipArchive, List<User> users)
        {
            //download in parallel (a few at a time), then add to the zip one at a time
            List<User> withAvatar = [.. users.Where(u => !string.IsNullOrEmpty(u.AvatarUrl)).DistinctBy(u => u.Id)];
            using SemaphoreSlim gate = new(8);
            Stream?[] avatars = Task.WhenAll(withAvatar.Select(async u =>
            {
                await gate.WaitAsync();
                try { return await GetStreamFromUrlAsync(u.AvatarUrl!); }
                finally { gate.Release(); }
            })).Result;
            for (int i = 0; i < withAvatar.Count; i++)
            {
                if (avatars[i] is Stream s)
                    _ = AddStreamEntry(zipArchive, s, "avatars/", withAvatar[i].Id.ToString() + withAvatar[i].FamilyName + ".png");
            }
        }
        private void AddUsersToOrg(int orgid, string mapKey)
        {
            IdMap users = GetUserMap(mapKey);
            //get the distinct values and add them to the orgmems
            IEnumerable<int> distinctValues = users.Values.Distinct();
            int member = dbContext.Roles.Where(r => r.Rolename == RoleName.Member).FirstOrDefault()?.Id ?? 5;
            foreach (int u in distinctValues)
            {
                if (dbContext.Organizationmemberships.FirstOrDefault(om => om.UserId == u && om.OrganizationId == orgid) == null)
                {
                    Organizationmembership om = new ()
                    {
                        UserId = u,
                        OrganizationId = orgid,
                        RoleId = member
                    };

                    dbContext.Organizationmemberships.Add(om);
                }
            }
            dbContext.SaveChanges();
        }
        private void AddUsersToGroup(int grpid, string mapKey)
        {
            IdMap users = GetUserMap(mapKey);
            //get the distinct values and add them to the orgmems
            IEnumerable<int> distinctValues = users.Values.Distinct();
            int member = dbContext.Roles.Where(r => r.Rolename == RoleName.Member).FirstOrDefault()?.Id ?? 5;
            foreach (int u in distinctValues)
            {
                if (dbContext.Groupmemberships.FirstOrDefault(om => om.UserId == u && om.GroupId == grpid) == null)
                {
                    Groupmembership om = new ()
                    {
                        UserId = u,
                        GroupId = grpid,
                        RoleId = member,
                    };

                    dbContext.Groupmemberships.Add(om);
                }
            }
            dbContext.SaveChanges();
        }

        private bool AddMediaEaf(
            int check,
            DateTime dtBail,
            ref int completed,
            ZipArchive zipArchive,
            List<Mediafile> media,
            string? nameTemplate
        )
        {
            if (DateTime.Now > dtBail)
                return false;
            if (completed <= check)
            {
                foreach (Mediafile m in media)
                {
                    AddEafEntry(zipArchive, NameFromTemplate(m, nameTemplate), mediaService.EAF(m));
                }
                completed++;
            }
            return true;
        }

        /*
        private bool AddMedia(int check, DateTime dtBail, ref int completed, ZipArchive zipArchive, List<Mediafile> media)
        {
            foreach (Mediafile m in media)
            {
                Logger.LogInformation($"{check} : {DateTime.Now} {dtBail}");
                if (DateTime.Now > dtBail) return false;
                if (completed <= check)
                {
                    if (!string.IsNullOrEmpty(m.S3File)) {
                        S3Response response = mediaService.GetFile(m.Id).Result;
                        AddStreamEntry(zipArchive, response.FileStream, "media/", m.S3File);
                        m.AudioUrl = "media/" + m.S3File;
                        AddEafEntry(zipArchive, m.S3File, mediaService.EAF(m));
                    }
                    completed++;
                }
                check++;
            };
            return true;
        }
        */
        private static void AddFont(ZipArchive zipArchive, HttpClient client, string cssFile)
        {
            string bucket = "https://s3.amazonaws.com/fonts.siltranscriber.org/";
            try
            {
                /* read the css file */
                string url = bucket + cssFile;
                HttpResponseMessage? response = client.GetAsync(url).Result;
                string css = response.Content.ReadAsStringAsync().Result;

                // example: /* CharisSIL.css */
                /*
                @font - face {
                    font - family: CharisSIL;
                    src: url('https://s3.amazonaws.com/fonts.siltranscriber.org/CharisSIL-R.ttf')
                  }
                */
                //extract the url
                int start = css.IndexOf("url('") + 4;
                if (start != 3)
                {
                    int end = css.IndexOf("')", start);
                    url = css[start..end];
                    string fontFile = url[(url.LastIndexOf('/') + 1)..];
                    url = bucket + fontFile;
                    _ = AddStreamEntry(zipArchive, url, "fonts/", fontFile);
                    css = css[..(start + 1)] + fontFile + css[end..];
                }
                ZipArchiveEntry entry = zipArchive.CreateEntry(
                    "fonts/" + cssFile,
                    CompressionLevel.Fastest
                );
                WriteEntry(entry, css);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Font file not found {0}", cssFile);
                Console.WriteLine(ex);
            }
        }

        private static void AddFonts(ZipArchive zipArchive, IEnumerable<string> fonts)
        {
            using HttpClient client = new ();
            foreach (string f in fonts)
            {
                string cssFile = f.Split(',')[0].Replace(" ", "") + ".css";
                AddFont(zipArchive, client, cssFile);
            }
        }


        private bool CheckAdd<TResource>(
            int check,
            DateTime dtBail,
            int callStart,
            ref int completed,
            ZipArchive zipArchive,
            string table,
            Func<List<TResource>> list
        ) where TResource : class, IIdentifiable
        {
            //a step already written by an earlier call costs nothing (and must not eat this call's time)
            if (completed > check)
                return true;
            //always do the first pending step of a call, even if setup used up the time,
            //otherwise a slow setup means the export never moves forward
            if (DateTime.Now > dtBail && check != callStart)
                return false;
            AddJsonEntry(zipArchive, table, list());
            completed++;
            return true;
        }

        private Fileresponse CheckProgress(string fileName, int lastAdd)
        {
            int startNext;
            string err = "";
            bool validDataRead = false;
            try
            {
                Stream ms = OpenFile(fileName + ".sss", out DateTime writeTime);
                StreamReader reader = new(ms);
                string data = reader.ReadToEnd();
                bool recent = writeTime > DateTime.Now.AddMinutes(data.Contains("writing") ? -8 : -4);

                //Logger.LogInformation("CheckProgress: fileName={fn}, lastAdd={la}, writeTime={wt}, recent={r}, dataLength={dl}",
                //    fileName, lastAdd, writeTime, recent, data.Length);

                if (recent)
                {
                    if (data.IndexOf('|') > 0)
                    {
                        err = data[(data.IndexOf('|') + 1)..];
                        data = data[..data.IndexOf('|')];
                    }
                    bool media = data.Contains(" media");
                    if (media)
                        data = data[..data.IndexOf(" media")];
                    if (int.TryParse(data, out startNext))
                    {
                        validDataRead = true;
                        if (media)
                            startNext += lastAdd;
                        //Logger.LogInformation("CheckProgress: Parsed startNext={sn} from status file", startNext);
                    }
                    else
                    {
                        //Logger.LogWarning("CheckProgress: Failed to parse data='{d}'", data);
                        startNext = 0;
                    }
                }
                else
                {
                    //Logger.LogWarning("CheckProgress: Status file not recent, writeTime={wt}", writeTime);
                    startNext = 0;
                }
            }
            catch (Exception ex)
            {
                //it's not there yet...
                Logger.LogWarning(ex, "CheckProgress: {sf} status file not available", fileName + ".sss");
                startNext = lastAdd + 1;
            }
            if (startNext < 0)
            {
                try
                {
                    S3Response resp = _S3Service.RemoveFile(fileName + ".sss", ExportFolder).Result;
                    resp = _S3Service.RemoveFile(fileName + ".tmp", ExportFolder).Result;
                }
                catch { }
            }
            else if (!validDataRead || startNext == 0)
            {
                // Only enforce lastAdd + 1 when we didn't get valid data or when the file is stale
                startNext = lastAdd + 1;
            }
            else
            {
                // We have valid data - use it, but ensure we're making progress
                startNext = Math.Max(startNext, lastAdd + 1);
            }

            string contentType = string.Concat("application/", (Path.GetExtension(fileName))[1..]);
            return new Fileresponse()
            {
                Message = startNext == -2 ? err : fileName,
                //get a signedurl for it if we're done
                FileURL =
                    startNext == -1
                        ? _S3Service.SignedUrlForGet(fileName, ExportFolder, contentType).Message
                        : "",
                Status =
                    startNext == -1
                        ? System.Net.HttpStatusCode.OK
                        : startNext == -2
                            ? System.Net.HttpStatusCode.RequestEntityTooLarge
                            : System.Net.HttpStatusCode.PartialContent,
                ContentType = contentType,
                Id = startNext,
            };
        }

        private Stream OpenFile(string fileName, out DateTime writeTime)
        {
            S3Response s3response = _S3Service.ReadObjectDataAsync(fileName, ExportFolder, true).Result;

            _ = DateTime.TryParse(s3response.Message, out writeTime);
            return s3response.FileStream ?? throw (new Exception("Export in progress " + fileName + "not found."));
        }

        private Stream GetMemoryStream(int start, string fileName, string ext)
        {
            Stream ms;
            if (start == 0)
            {
                ms = new MemoryStream();
                try
                {
                    S3Response resp = _S3Service.RemoveFile(fileName + ".sss", ExportFolder).Result;
                }
                catch { }
                ;
            }
            else
            {
                ms = OpenFile(fileName + ext, out _);
            }
            return ms;
        }

        private Fileresponse WriteMemoryStream(
            Stream ms,
            string fileName,
            int startNext,
            string ext
        )
        {
            S3Response s3response;
            string contentType = string.Concat("application/", ext[1..]);
            ms.Position = 0;
            fileName += ext;
            s3response = _S3Service
                .UploadFileAsync(ms, true, fileName, ExportFolder)
                .Result;
            return s3response.Status == HttpStatusCode.OK
                ? new Fileresponse()
                {
                    Message = fileName,
                    FileURL = "",
                    Status = HttpStatusCode.PartialContent,
                    ContentType = contentType,
                    Id = Math.Abs(startNext),
                }
                : throw new Exception(s3response.Message);
        }

        private void AddBurritoMeta(
            ZipArchive zipArchive,
            Project project,
            List<Mediafile> mediafiles
        )
        {
            Dictionary<string, string> mimeMap = new()
            {
                { "mp3", "audio/mpeg" },
                { "webm", "audio/webm;codecs=opus" },
                { "mka", "audio/webm;codecs=pcm" },
                { "wav", "audio/wav" },
                { "m4a", "audio/x-m4a" },
                { "ogg", "audio/ogg;codecs=opus" },
                { "itf", "application/itf" },
                { "ptf", "application/ptf" },
                { "jpg", "image/jpeg" },
                { "svg", "image/svg+xml" },
                { "png", "image/png" },
            };

            ZipArchiveEntry entry = zipArchive.CreateEntry(
                "metadata.json",
                CompressionLevel.Fastest
            );
            string metastr = LoadResource("burritometa.json");
            Dictionary<string, List<string>> scopes = [];
            List<string> formats = [];

            dynamic? root = Newtonsoft.Json.JsonConvert.DeserializeObject(metastr) ?? throw new Exception("Bad Meta" + metastr);
            root.meta.version = "0.3.1";
            root.meta.category = "source";
            root.meta.generator.softwareName = "SIL Audio Project Manager";
            root.meta.generator.softwareVersion =
                dbContext.Currentversions.FirstOrDefault()?.DesktopVersion ?? "unknown";
            root.meta.generator.userName = CurrentUser()?.Name ?? "unknown";
            root.meta.defaultLanguage = project.Language;
            root.meta.dateCreated = DateTime.Now.ToString("o");
            root.identification.name.en = project.Name;
            root.identification.description.en = project.Description;
            root.languages[0].tag = project.Language;
            root.languages[0].name.en = project.LanguageName;

            mediafiles.ForEach(m => {
                //get stored book and ref out of audioquality
                string[] split = (m.AudioQuality ?? "|").Split("|");
                string book = split.Length > 0 ? split[0] : "";
                string reference = split.Length > 1 ? split[1] : "";
                if (string.IsNullOrWhiteSpace(book) || string.IsNullOrWhiteSpace(reference))
                    return;
                if (!scopes.ContainsKey(book))
                    scopes.Add(book, []);
                scopes[book].Add(reference);
                string ext = Path.GetExtension(m.AudioUrl ?? "").TrimStart('.');
                if (!formats.Contains(ext))
                    formats.Add(ext);
                root.ingredients[m.AudioUrl] = new JObject();
                if (mimeMap.TryGetValue(ext, out string? value))
                    root.ingredients[m.AudioUrl].mimeType = value;
                root.ingredients[m.AudioUrl].size = m.Filesize;
                string scopestr = string.Format("{{[{0}]:[{1}]}}", book, reference);
                root.ingredients[m.AudioUrl].scope = new JObject();
                root.ingredients[m.AudioUrl].scope[book] = JToken.FromObject(
                    new string[] { reference }
                );
            });
            for (int n = 0; n < formats.Count; n++)
            {
                string name = "format" + (n + 1).ToString();
                root.type.flavorType.flavor.formats[name] = new JObject();
                root.type.flavorType.flavor.formats[name].compression = formats[n];
            }
            foreach (KeyValuePair<string, List<string>> item in scopes)
            {
                root.type.flavorType.currentScope[item.Key] = JToken.FromObject(
                    item.Value.ToArray()
                );
            }
            WriteEntry(
                entry,
                Newtonsoft.Json.JsonConvert.SerializeObject(
                    root,
                    Newtonsoft.Json.Formatting.Indented
                )
            );
        }

        private static string ScriptureFullPath(string? language, Passage? passage, Mediafile m)
        {
            return passage == null || language == null
                ? ""
                : "release/audio/"
                + passage.Book
                + "/"
                + string.Format(
                    "{0}-{1}-{2}-{3}-{4}v{5}{6}",
                    language,
                    passage.Book,
                    ToStr(passage.StartChapter).PadLeft(3, '0'),
                    ToStr(passage.StartVerse).PadLeft(3, '0'),
                    ToStr(passage.EndVerse).PadLeft(3, '0'),
                    m.VersionNumber,
                    Path.GetExtension(m.S3File)
                );
        }
        private static string IPFullPath(Mediafile m)
        {
            //todo...what should go here?
            return string.Format("ip/{0}-{1}", m.PerformedBy, Path.GetExtension(m.S3File));
        }
        private List<Mediafile> AddBurritoMedia(
            ZipArchive zipArchive,
            Project project,
            List<Mediafile> mediafiles
        )
        {
            IEnumerable<Intellectualproperty>? ip = mediafiles.Join(dbContext.IntellectualPropertys.Where(ip => ip.OrganizationId == project.OrganizationId), m=> m.PerformedBy, i => i.RightsHolder, (m, i) => i);
            List<Mediafile>? ipMedia = [.. ip.Join(dbContext.Mediafiles, ip => ip.ReleaseMediafileId, m => m.Id, (ip, m) => m)];

            mediafiles.ForEach(m => {
                Passage? passage = dbContext.Passages
                    .Where(p => p.Id == m.PassageId)
                    .FirstOrDefault();
                //S3File has just the filename
                //AudioUrl has the signed GetUrl which has the path + filename as url (so spaces changed etc) + signed stuff
                //change the audioUrl to have the offline path + filename
                //change the s3File to have the onlinepath + filename
                m.AudioQuality = passage?.Book + "|" + passage?.Reference; //store these here temporarily
                m.AudioUrl = ScriptureFullPath(project?.Language, passage, m);
                m.S3File = mediaService.DirectoryName(m) + "/" + m.S3File;
            });
            ipMedia.ForEach(m => {
                m.AudioUrl = IPFullPath(m);
                m.S3File = mediaService.DirectoryName(m) + "/" + m.S3File;
            });
            List<Mediafile> allMedia = [.. mediafiles.Concat(ipMedia)];
            AddJsonEntry(zipArchive, "attachedmediafiles", allMedia);
            return allMedia;
        }
        private static string ToStr(int? value)
        {
            return value?.ToString() ?? "";
        }
        private string NameFromTemplate(Mediafile m, string? nameTemplate)
        {
            //expecting template to have
            //{BOOK}{SECT}{TITLE}{PASS}{REF}{VERS}
            if (nameTemplate == null) //don't look anything up (2 db round trips per media) when we won't use it
                return m.S3File ?? "";
            Passage? passage = dbContext.Passages.Find(m.PassageId??0);
            Section? section = dbContext.Sections.Find(passage?.SectionId??0);

            if (nameTemplate == null || passage == null || section == null)
                return m.S3File ?? "";

            bool flat = passage.Sequencenum == 1 && (dbContext.Plans.Find(section.PlanId)?.Flat ?? false);
            string name = nameTemplate.Replace("{BOOK}", passage.Book)
                                .Replace("{SECT}", section.Sequencenum.ToString().PadLeft(3, '0'))
                                .Replace("{TITLE}", section.Name)
                                .Replace("{VERS}", "v" + (m.VersionNumber??1).ToString());
            if (!flat)
                name = name.Replace("{PASS}", passage.Sequencenum.ToString().PadLeft(3, '0'));
            if (name.Contains("{REF}"))
            {
                string pref = passage.StartChapter > 0
                        ? passage.StartChapter == passage.EndChapter ? string.Format(
                                "{0}_{1}{2}",
                                ToStr(passage.StartChapter).PadLeft(3, '0'),
                                ToStr(passage.StartVerse).PadLeft(3, '0'),
                                passage.StartVerse == passage.EndVerse ? "" :
                                '-' + ToStr(passage.EndVerse).PadLeft(3, '0')
                            ) : string.Format(
                                "{0}_{1}-{2}_{3}",
                                ToStr(passage.StartChapter).PadLeft(3, '0'),
                                ToStr(passage.StartVerse).PadLeft(3, '0'),
                                ToStr(passage.EndChapter).PadLeft(3, '0'),
                                ToStr(passage.EndVerse).PadLeft(3, '0'))
                        : passage.Reference ?? "";
                if (pref.Length == 0 && !nameTemplate.Contains("{PASS}"))
                {   //do I have enough info without ref?
                    if (flat && !nameTemplate.Contains("{SECT}") && !nameTemplate.Contains("{TITLE}"))
                        pref = section.Name ?? "S" + section.Sequencenum.ToString().PadLeft(3, '0');
                    else if (!flat)
                        pref = (nameTemplate.Contains("{SECT}") ? "" : "S" + section.Sequencenum.ToString().PadLeft(3, '0')) + "_P" + passage.Sequencenum.ToString().PadLeft(3, '0');
                }
                name = name.Replace("{REF}", pref);
            }
            if (name.Replace("_", "") == "" || name.StartsWith("_v"))
                name = "S" + section.Sequencenum.ToString().PadLeft(3, '0') + (flat ? "" : "_P" + passage.Sequencenum.ToString().PadLeft(3, '0'));
            return FileName.CleanFileName(name) + Path.GetExtension(m.S3File);
        }
        //DirectoryName(mediafile) loads the plan, project and org each time - remember it per plan
        private string CachedDirectoryName(Mediafile m, Dictionary<int, string> byPlan)
        {
            if (m.S3Folder != null)
                return m.S3Folder.TrimEnd('/');
            int planId = m.Plan?.Id ?? m.PlanId;
            if (!byPlan.TryGetValue(planId, out string? dir))
            {
                dir = mediaService.DirectoryName(m);
                byPlan[planId] = dir;
            }
            return dir;
        }
        private void AddAttachedMedia(ZipArchive zipArchive, List<Mediafile> mediafiles, string? nameTemplate)
        {
            Dictionary<int, string> dirByPlan = [];
            mediafiles.ForEach(m => {
                //S3File has just the filename
                //AudioUrl has the signed GetUrl which has the path + filename as url (so spaces changed etc) + signed stuff
                //change the audioUrl to have the offline path + filename
                //change the s3File to have the onlinepath + filename
                m.AudioUrl = "media/" + NameFromTemplate(m, nameTemplate);
                m.S3File = CachedDirectoryName(m, dirByPlan) + "/" + m.S3File;
            });

            AddJsonEntry(zipArchive, "attachedmediafiles", mediafiles);
        }

        public Fileresponse ExportProjectAudio(
            int projectid,
            string artifactType,
            string? idList,
            int start,
            bool addElan,
            string? nameTemplate
        )
        {
            int LAST_ADD = 0;
            const string ext = ".zip";
            int startNext = start;

            IQueryable<Project> projects = dbContext.Projects.Where(p => p.Id == projectid);
            Project project = projects.First();
            string fileName = string.Format(
                "APM{0}_{1}_{2}_{3}",
                 CurrentUser()?.Id,
                project.Id.ToString(),
                FileName.CleanFileName(project.Name + artifactType),
                addElan ? "Elan" : "Audio"
            );
            if (start > LAST_ADD)
                return CheckProgress(fileName + ext, LAST_ADD);
            if (start == 0)
            {
                Stream ms = GetMemoryStream(start, fileName, ext);
                using (ZipArchive zipArchive = new(ms, ZipArchiveMode.Update, true))
                {
                    DateTime exported = AddCheckEntry(
                        zipArchive,
                        dbContext.Currentversions.FirstOrDefault()?.SchemaVersion ?? 11
                    );
                    List<Mediafile> mediafiles = [.. dbContext.Mediafiles.Where(x => (idList ?? "").Contains("," + x.Id.ToString() + ","))];
                    AddJsonEntry(zipArchive, Tables.Mediafiles, mediafiles);
                    if (addElan)
                        _ = AddMediaEaf(
                            0,
                            DateTime.Now.AddSeconds(15),
                            ref startNext,
                            zipArchive,
                            mediafiles, nameTemplate
                        );
                    AddAttachedMedia(zipArchive, mediafiles, nameTemplate);
                    startNext = 1;
                }
                WriteMemoryStream(ms, fileName, startNext, ext);
            }
            _ = _SQSService.SendExportMessage(project.Id, ExportFolder, fileName + ext, 0);
            return new()
            {
                Message = fileName + ext,
                FileURL = "",
                Status = HttpStatusCode.PartialContent,
                ContentType = "application/zip",
                Id = Math.Abs(startNext),
            };
        }

        public Fileresponse ExportBurrito(int projectid, string? idList, int start)
        {
            int LAST_ADD = 0;
            const string ext = ".zip";
            int startNext = start;

            IQueryable<Project> projects = dbContext.Projects.Where(p => p.Id == projectid);
            Project project = projects.First();
            string fileName = string.Format(
                "APM{0}_{1}_{2}_Burrito",
                CurrentUser()?.Id,
                project.Id.ToString(),
                FileName.CleanFileName(project.Name)
            );
            //do we already have one going?
            Fileresponse? going = CheckProgress(fileName + ext, start == 0 ? -1 : LAST_ADD);
            if (going.Id != 0)
                return going;

            Stream ms = GetMemoryStream(start, fileName, ext);
            using (ZipArchive zipArchive = new(ms, ZipArchiveMode.Update, true))
            {
                List<Mediafile> mediaList = [.. dbContext.Mediafiles.Where(x => (idList ?? "").Contains("," + x.Id.ToString() + ","))];
                mediaList = AddBurritoMedia(zipArchive, project, mediaList);
                AddBurritoMeta(zipArchive, project, mediaList);
                startNext = 1;
            }
            WriteMemoryStream(ms, fileName, startNext, ext);
            //add the mediafiles
            _ = _SQSService.SendExportMessage(project.Id, ExportFolder, fileName + ext, 0);
            return new()
            {
                Message = fileName + ext,
                FileURL = "",
                Status = HttpStatusCode.PartialContent,
                ContentType = "application/zip",
                Id = Math.Abs(startNext),
            };
        }
        private IQueryable<Intellectualproperty> OrgIPs(IQueryable<Organization> orgs)
        {
            return dbContext.IntellectualPropertyData.Where(x => !x.Archived).Join(
                        orgs,
                        i => i.OrganizationId,
                        o => o.Id,
                        (i, o) => i);
        }
        private IQueryable<Mediafile> PlanMedia(IQueryable<Plan> plans)
        {
            return plans
                        .Join(dbContext.MediafilesData, p => p.Id, m => m.PlanId, (p, m) => m)
                        .Where(x => !x.Archived);
        }
        private IQueryable<Sectionresource> SectionResources(IQueryable<Section> sections)
        {
            return dbContext.Sectionresources
                        .Join(sections, r => r.SectionId, s => s.Id, (r, s) => r)
                        .Where(x => !x.Archived).OrderBy(r => r.Id);
        }
        private IEnumerable<Mediafile> CategoryMedia(IQueryable<Artifactcategory> categories)
        {
            return dbContext.Mediafiles
                        .Join(categories, m => m.Id, c => c.TitleMediafileId, (m, c) => m)
                        .Where(x => !x.Archived);
        }
        private IEnumerable<Mediafile> PlanSourceMedia(IQueryable<Sectionresource> sectionresources)
        {
            //get the mediafiles associated with section resources
            IQueryable<Mediafile> resourcemediafiles = dbContext.Mediafiles
                        .Join(sectionresources, m => m.Id, r => r.MediafileId, (m, r) => m)
                        .Where(x => !x.Archived);

            //now get any shared resource mediafiles associated with those mediafiles
            IEnumerable<Mediafile> sourcemediafiles = [.. dbContext.Mediafiles
                        .Join(
                            resourcemediafiles,
                            m => m.PassageId,
                            r => r.ResourcePassageId,
                            (m, r) => m
                        )
                        .Where(x => x.ReadyToShare && !x.Archived)];
            //pick just the highest version media per passage
            List<Mediafile> latest = [.. (
                from m in sourcemediafiles
                group m by m.PassageId into grp
                select grp.OrderByDescending(m => m.VersionNumber).First())];
            sourcemediafiles = latest;
            Dictionary<int, Mediafile> latestByPassage = latest
                .Where(s => s.PassageId != null)
                .ToDictionary(s => (int)s.PassageId!, s => s);

            Dictionary<int, string> dirByPlan = [];
            foreach (
                Mediafile mf in resourcemediafiles.ToList().Where(m => m.ResourcePassageId != null)
            )
            { //make sure we have the latest
                Mediafile? res = latestByPassage.GetValueOrDefault((int)mf.ResourcePassageId!);
                if (res?.S3File != null)
                    mf.AudioUrl = _S3Service
                        .SignedUrlForGet(
                            res.S3File,
                            CachedDirectoryName(res, dirByPlan),
                            res.ContentType ?? ""
                        )
                        .Message;
                _ = dbContext.Mediafiles.Update(mf);  //do I need to do a saveChanges?
            }
            dbContext.SaveChanges();
            return sourcemediafiles;
        }
        private static IEnumerable<Mediafile> AttachedMedia(List<Mediafile> myMedia)
        {
            return myMedia
                        .Where(x => (x.PassageId != null || x.ArtifactTypeId != null) &&
                            x.ResourcePassageId == null && !x.Archived && x.ContentType != "text/markdown").Distinct();

        }
        private IQueryable<Discussion> PlanDiscussions(IQueryable<Mediafile> myMedia)
        {
            return dbContext.Discussions
                        .Join(myMedia, d => d.MediafileId, m => m.Id, (d, m) => d)
                        .Where(x => !x.Archived);
        }
        private List<Mediafile> ProjectMedia(
            IQueryable<Orgkeytermtarget> orgkeytermtargets,
            IQueryable<Artifactcategory> categories,
            IQueryable<Sectionresource> sectionresources,
            IQueryable<Intellectualproperty> ip,
            IQueryable<Plan> plans,
            IQueryable<Note> supportingNotes,
            IQueryable<Bible> bibles)
        {
            IQueryable<Mediafile> okttmedia = orgkeytermtargets.Join(dbContext.MediafilesData, o => o.MediafileId, m => m.Id, (o, m) => m);
            IQueryable<Mediafile> ipmedia = ip.Join(dbContext.MediafilesData, ip => ip.ReleaseMediafileId, m=> m.Id, (ip, m) => m).Where(x => !x.Archived);
            IEnumerable<Mediafile> sourcemediafiles = PlanSourceMedia(sectionresources);
            IEnumerable<Mediafile> categorymediafiles =  CategoryMedia(categories);
            IQueryable<Mediafile> sharedNoteMedia = supportingNotes.Join(
                                          dbContext.MediafilesData, n => n.MediafileId, m => m.Id, (n, m) => m);
            IQueryable<Mediafile> bibleMedia = bibles.Join(
                                          dbContext.MediafilesData, b => b.BibleMediafileId, m => m.Id, (b, m) => m);
            IQueryable<Mediafile> bibleisoMedia = bibles.Join(
                                          dbContext.MediafilesData, b => b.IsoMediafileId, m => m.Id, (b, m) => m);
            List<Mediafile> pm = [.. PlanMedia(plans)];
            List<Mediafile> myMedia = [.. pm
                                .Concat([.. okttmedia])
                                .Concat([.. ipmedia])
                                .Concat([.. sourcemediafiles])
                                .Concat([.. categorymediafiles])
                                .Concat([.. sharedNoteMedia])
                                .Concat([.. bibleMedia])
                                .Concat([.. bibleisoMedia])
                                .DistinctBy(m => m.Id)];
            myMedia.AddRange(ReferencedSourceMedia(myMedia));
            return [.. myMedia.OrderBy(m => m.Id)];
        }
        //media that the exported media points to (SourceMedia, RenderSourceMedia) must be exported too,
        //otherwise the import has nothing to map those ids to
        private List<Mediafile> ReferencedSourceMedia(List<Mediafile> media)
        {
            HashSet<int> have = [.. media.Select(m => m.Id)];
            List<Mediafile> added = [];
            List<Mediafile> current = media;
            //follow chains (source of a source) but don't loop forever
            for (int depth = 0; depth < 5 && current.Count > 0; depth++)
            {
                List<int> missing = [.. current
                    .SelectMany(m => new[] { m.SourceMediaId, m.RenderSourceMediaId })
                    .Where(id => id != null && !have.Contains((int)id))
                    .Select(id => (int)id!)
                    .Distinct()];
                if (missing.Count == 0)
                    break;
                current = [.. dbContext.MediafilesData.Where(m => missing.Contains(m.Id) && !m.Archived)];
                current.ForEach(m => have.Add(m.Id));
                added.AddRange(current);
            }
            return added;
        }
        public Fileresponse ExportProjectPTF(int projectId, int start)
        {
            const int LAST_ADD = 26;
            const string ext = ".ptf";
            int startNext = start;
            //give myself 15 seconds to get as much as I can...
            //15s, or less if a cold start already used some of the lambda's 29s: a step started just before
            //the cutoff can take several seconds (media batches may run 8s past it), so keep 14s in reserve
            DateTime dtBail = BailTime(15, 14);

            IQueryable<Project> projects = dbContext.Projects.Where(p => p.Id == projectId);
            Project project = projects.First();
            string fileName = string.Format(
                "APM{0}_{1}_{2}",
                CurrentUser()?.Id,
                project.Id.ToString(),
                FileName.CleanFileName(project.Name)
            );
            if (start == 0)
            {
                Fileresponse? going = CheckProgress(fileName + ext, -1);
                if (going.Id != 0)
                    return going;
            }
            if (start > LAST_ADD)
            {
                return CheckProgress(fileName + ext, LAST_ADD);
            }
            Stream ms = GetMemoryStream(start, fileName, ext);
            if (start >= 0)
            {
                using ZipArchive zipArchive = new(ms, ZipArchiveMode.Update, true);
                IQueryable<Organization> primaryOrg = dbContext.Organizations.Where(
                        o => o.Id == project.OrganizationId
                    );
                IQueryable<VWProject> sharednotes = dbContext.VWProjects.Where(x => x.ProjectId == project.Id && x.SharedResourceId != null);
                IQueryable<Note> supportingNotes = dbContext.Notes
                    .Join(sharednotes, n => n.ResourceId, sn => sn.SharedResourceId, (n, sn) => n);
                //everything below is only queried when a step in this call needs it - a resumed call must not
                //spend its time budget on setup for steps that are already in the file
                List<int>? supportingCategoryIdList = null;
                List<int> supportingCategoryIds()
                {
                    if (supportingCategoryIdList == null)
                    {
                        List<int> supportingSharedResourceIds = [.. sharednotes.Select(n => n.SharedResourceId ?? 0).Distinct()];
                        supportingSharedResourceIds.AddRange([.. supportingNotes.Select(n => n.ResourceId ?? 0).Distinct()]);
                        supportingCategoryIdList = [.. dbContext.SharedresourcesData
                            .Where(sr => !sr.Archived && sr.ArtifactCategoryId != null && supportingSharedResourceIds.Contains(sr.Id))
                            .Select(sr => sr.ArtifactCategoryId ?? 0)
                            .Distinct()];
                    }
                    return supportingCategoryIdList;
                }
                IQueryable<Intellectualproperty>? ip = OrgIPs(primaryOrg);
                IQueryable<Plan> plans = projects
                    .Join(dbContext.PlansData, p => p.Id, pl => pl.ProjectId, (p, pl) => pl)
                    .Where(x => !x.Archived);
                IQueryable<Artifactcategory> categories()
                {
                    List<int> categoryIds = supportingCategoryIds();
                    return dbContext.Artifactcategorys.Where(a =>
                                    (   a.OrganizationId == null
                                        || a.OrganizationId == project.OrganizationId
                                        || categoryIds.Contains(a.Id)
                                    ) && !a.Archived);
                }

                IQueryable<Orgkeytermtarget> orgkeytermtargets = dbContext.OrgKeytermTargetsData.Where(
                                a => (a.OrganizationId == project.OrganizationId) && !a.Archived
                            );
                IQueryable<Section> sections = plans
                    .Join(dbContext.SectionsData, p => p.Id, s => s.PlanId, (p, s) => s)
                    .Where(x => !x.Archived);
                IQueryable<Sectionresource> sectionresources = SectionResources(sections);
                IQueryable<Bible> orgBibles = dbContext.Organizationbibles.Where(om => om.OrganizationId == project.OrganizationId && !om.Archived)
                    .Join(dbContext.BiblesData.Where(b => !b.Archived), ob => ob.BibleId, b => b.Id, (ob, b) => b);
                //ProjectMedia is expensive (PlanSourceMedia signs urls and saves) - only build it in a call that has a step needing it
                List<Mediafile>? projectMedia = null;
                List<Mediafile> mediafiles() => projectMedia ??= ProjectMedia(orgkeytermtargets, categories(),
                    sectionresources, ip, plans, supportingNotes, orgBibles);
                List<int>? planIds = null;
                IQueryable<Plan> supportingPlans()
                {
                    planIds ??= [.. mediafiles().Select(m => m.PlanId).Distinct()];
                    return dbContext.PlansData.Where(p => planIds.Contains(p.Id) && p.ProjectId != project.Id);
                }
                IQueryable<Project> supportingProjects()
                {
                    List<int> projIds = [.. supportingPlans().Select(p => p.ProjectId)];
                    return dbContext.ProjectsData.Where(p => projIds.Contains(p.Id));
                }
                //supporting orgs depend on the supporting projects, which need the (slow) project media list,
                //so they're written with the supportingprojects step rather than in the setup call
                List<Organization> supportingOrgs(List<Project> supportingProjectList)
                {
                    List<int> supportingOrgIds = [];
                    //notes are only shared within one organization so we don't need to check those
                    supportingOrgIds.AddRange([.. dbContext.Organizations
                        .Where(o => !o.Archived && o.Name == "BibleMedia")
                        .Select(o => o.Id)]);
                    List<int> categoryIds = supportingCategoryIds();
                    supportingOrgIds.AddRange([.. dbContext.Artifactcategorys
                        .Where(ac => !ac.Archived && categoryIds.Contains(ac.Id))
                        .Select(ac => ac.OrganizationId)
                        .Where(oid => oid != null && oid != project.OrganizationId)
                        .Select(oid => oid ?? 0)
                        .Distinct()]);
                    supportingOrgIds.AddRange([.. supportingProjectList
                        .Select(p => p.OrganizationId)
                        .Where(oid => oid != project.OrganizationId)
                        .Distinct()]);
                    return [.. dbContext.Organizations.Where(o => supportingOrgIds.Contains(o.Id))];
                }
                if (start == 0)
                {
                    Dictionary<string, string> fonts = new()
                    {
                        { "Charis SIL", "" }
                    };
                    DateTime exported = AddCheckEntry(
                        zipArchive,
                        dbContext.Currentversions.FirstOrDefault()?.SchemaVersion ?? 11
                    );
                    AddJsonEntry(
                        zipArchive,
                        Tables.ActivityStates,
                        dbContext.Activitystates.ToList()
                    );
                    AddJsonEntry(zipArchive, Tables.Integrations, dbContext.Integrations.ToList());
                    AddJsonEntry(zipArchive, Tables.PassageTypes, dbContext.Passagetypes.ToList());
                    AddJsonEntry(zipArchive, Tables.PlanTypes, dbContext.Plantypes.ToList());
                    AddJsonEntry(zipArchive, Tables.ProjectTypes, dbContext.Projecttypes.ToList());
                    AddJsonEntry(zipArchive, Tables.Roles, dbContext.Roles.ToList());
                    AddJsonEntry(
                        zipArchive,
                        Tables.WorkflowSteps,
                        dbContext.Workflowsteps.ToList()
                    );
                    //org
                    List<Organization> primaryOrgAsList = [.. primaryOrg];

                    AddOrgLogos(zipArchive, primaryOrgAsList);
                    AddJsonEntry(zipArchive, Tables.Organizations, primaryOrgAsList);

                    //groups
                    IQueryable<Group> groups = dbContext.GroupsData.Join(
                        primaryOrg,
                        g => g.OwnerId,
                        o => o.Id,
                        (g, o) => g
                    );
                    List<Groupmembership> gms = [.. groups
                        .Join(
                            dbContext.Groupmemberships,
                            g => g.Id,
                            gm => gm.GroupId,
                            (g, gm) => gm
                        )
                        .Where(gm => !gm.Archived)];
                    //query by id - joining the in-memory list to dbContext.Users pulled the whole Users table into memory
                    List<int> memberUserIds = [.. gms.Select(gm => gm.UserId).Distinct()];
                    List<User> userList = [.. dbContext.Users.Where(u => memberUserIds.Contains(u.Id) && !u.Archived)];

                    foreach (string? font in gms.Where(gm => gm.Font != null).Select(gm => gm.Font))
                    {
                        if (font != null)
                            fonts[font] = ""; //add it if it's not there
                    }
                    foreach (
                        string? font in projects
                            .Where(p => p.DefaultFont != null)
                            .Select(p => p.DefaultFont)
                    )
                    {
                        if (font != null)
                            fonts[font] = ""; //add it if it's not there
                    }
                    AddFonts(zipArchive, fonts.Keys);
                    AddUserAvatars(zipArchive, userList);

                    AddJsonEntry(
                        zipArchive,
                        Tables.IntellectualPropertys,
                        ip.ToList()
                    );
                    AddJsonEntry(
                        zipArchive,
                        Tables.Groups,
                        groups.Where(g => !g.Archived).ToList()
                    );
                    //groupmemberships
                    AddJsonEntry(zipArchive, Tables.GroupMemberships, gms);
                    AddJsonEntry(zipArchive, Tables.Users, userList);

                    //organizationmemberships
                    List<Organizationmembership> orgmems = [.. dbContext.Organizationmemberships
                        .Where(om => memberUserIds.Contains(om.UserId) && om.OrganizationId == project.OrganizationId && !om.Archived)];
                    AddJsonEntry(zipArchive, Tables.OrganizationMemberships, orgmems);

                    //projects
                    AddJsonEntry(zipArchive, Tables.Projects, projects.ToList());
                    startNext = 1;
                }
                do //give me something to break out of
                {
                    if (
                        !CheckAdd(
                            1,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.ProjectIntegrations,
                            () => projects
                                .Join(
                                    dbContext.ProjectintegrationsData,
                                    p => p.Id,
                                    pi => pi.ProjectId,
                                    (p, pi) => pi
                                )
                                .Where(x => !x.Archived)
                                .ToList()
                        )
                    )
                        break;
                    //plans
                    if (
                        !CheckAdd(
                            2,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            "supportingprojects",
                            () =>
                            {
                                List<Project> supportingProjectList = [.. supportingProjects()];
                                AddJsonEntry(zipArchive, "supportingorgs", supportingOrgs(supportingProjectList));
                                return supportingProjectList;
                            }
                        )
                    )
                        break;
                    if (
                        !CheckAdd(
                            3,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.Plans,
                            () => plans.Concat(supportingPlans()).ToList()
                        )
                    )
                        break;
                    //sections

                    IQueryable<Section> supportingSections = dbContext.SectionsData.Join(
                        supportingNotes, s => s.Id, n => n.SectionId, (s,n) => s);
                    IQueryable<Passage> passages = sections
                        .Join(dbContext.PassagesData, s => s.Id, p => p.SectionId, (s, p) => p)
                        .Where(x => !x.Archived);
                    IQueryable<Passage>  supportingPassages = dbContext.PassagesData.Join(
                                               supportingNotes, p => p.Id, n => n.PassageId, (p,n) => p);
                    IQueryable<int> exportedSectionIds = sections
                        .Select(s => s.Id)
                        .Concat(supportingSections.Select(s => s.Id));
                    IQueryable<int> exportedPassageIds = passages
                        .Select(p => p.Id)
                        .Concat(supportingPassages.Select(p => p.Id));
                    if (
                        !CheckAdd(
                            4,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.Sections,
                            () => sections.Concat(supportingSections).ToList()
                        )
                    )
                        break;
                    //passages
                    if (
                        !CheckAdd(
                            5,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.Passages,
                            () => passages.ToList().Concat(supportingPassages).ToList()
                        )
                    )
                        break;
                    //passagestatechanges
                    IQueryable<Passagestatechange> passagestatechanges = passages.Join(
                        dbContext.Passagestatechanges,
                        p => p.Id,
                        psc => psc.PassageId,
                        (p, psc) => psc
                    );
                    if (
                        !CheckAdd(
                            6,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.PassageStateChanges,
                            () => passagestatechanges.ToList()
                        )
                    )
                        break;

                    if (
                        !CheckAdd(
                            7,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.Mediafiles,
                            () => mediafiles().OrderBy(m => m.Id).ToList()
                        )
                    )
                        break;

                    if (
                        !CheckAdd(
                            8,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.Mediareplacements,
                            () => dbContext.MediareplacementsData
                                .Where(mr => !mr.Archived && exportedPassageIds.Contains(mr.PassageId))
                                .OrderBy(mr => mr.Id)
                                .ToList()
                        )
                    )
                        break;

                    if (
                        !CheckAdd(
                            9,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.ArtifactCategorys,
                            () => categories().ToList()
                        )
                    )
                        break;
                    if (
                        !CheckAdd(
                            10,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.ArtifactTypes,
                            () => dbContext.Artifacttypes.ToList()
                        )
                    )
                        break;
                    if (
                        !CheckAdd(
                            11,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.OrgWorkflowSteps,
                            () => dbContext.OrgworkflowstepsData
                                .Where(
                                    a => (a.OrganizationId == project.OrganizationId) && !a.Archived
                                )
                                .ToList()
                        )
                    )
                        break;
                    IQueryable<Discussion> discussions = PlanDiscussions(PlanMedia(plans));
                    if (
                        !CheckAdd(
                            12,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.Discussions,
                            () => discussions.ToList()
                        )
                    )
                        break;
                    if (
                        !CheckAdd(
                            13,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.Comments,
                            () => dbContext.Comments
                                .Join(discussions, c => c.DiscussionId, d => d.Id, (c, d) => c)
                                .Where(x => !x.Archived)
                                .ToList()
                        )
                    )
                        break;

                    if (
                        !CheckAdd(
                            14,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.SectionResources,
                            () => sectionresources.ToList()
                        )
                    )
                        break;
                    if (
                        !CheckAdd(
                            15,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.SectionResourceUsers,
                            () => sectionresources
                                .Join(
                                    dbContext.Sectionresourceusers,
                                    r => r.Id,
                                    u => u.SectionResourceId,
                                    (r, u) => u
                                )
                                .Where(x => !x.Archived)
                                .ToList()
                        )
                    )
                        break;

                    IQueryable<Orgkeyterm>? orgkeyterms = dbContext.OrgKeytermsData
                                    .Where(
                                        a => (a.OrganizationId == project.OrganizationId) && !a.Archived
                                    );
                    if (
                        !CheckAdd(
                            16,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.OrgKeyTerms,
                            () => orgkeyterms.ToList()
                        )
                    )
                        break;
                    if (
                        !CheckAdd(
                            17,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.OrgKeyTermReferences,
                            () => dbContext.OrgKeytermReferencesData
                                .Join(orgkeyterms, r => r.OrgkeytermId, k => k.Id, (r, k) => r)
                                .ToList()
                        )
                        )
                        break;

                    if (
                        !CheckAdd(
                            18,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.OrgKeyTermTargets,
                            () => orgkeytermtargets.ToList()
                        )
                    )
                        break;
                    //only look these up in a call that still has the shared resource steps to do
                    List<int>? srIds = null;
                    IQueryable<Sharedresource> sharedresources()
                    {
                        if (srIds == null)
                        {
                            srIds = [.. sharednotes.Select(n => n.SharedResourceId ?? 0).Distinct()];
                            srIds.AddRange([.. supportingNotes.Select(n => n.ResourceId ?? 0).Distinct()]);
                            //add non-shared resources that are attached to passages in this project
                            srIds.AddRange([.. dbContext.Sharedresources.Join(passages, sr => sr.PassageId, p => p.Id, (sr, p) => sr.Id)]);
                        }
                        return dbContext.SharedresourcesData.Where(a => !a.Archived && srIds.Contains(a.Id));
                    }
                    if (
                        !CheckAdd(
                            19,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.SharedResources,
                            () => sharedresources().ToList()
                        )
                    )
                        break;
                    if (
                        !CheckAdd(
                            20,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.SharedResourceReferences,
                            () => dbContext.SharedresourcereferencesData
                                .Join(sharedresources(), r => r.SharedResourceId, k => k.Id, (r, k) => r)
                                .ToList()
                        )
                    )
                        break;
                    //organizationschemes
                    IQueryable<Organizationscheme> schemes =dbContext.Organizationschemes
                                .Where(s => s.OrganizationId == project.OrganizationId && !s.Archived);
                    if (
                       !CheckAdd(
                           21,
                           dtBail,
                           start,
                           ref startNext,
                           zipArchive,
                           Tables.OrganizationSchemes,
                           () => schemes.ToList()
                       )
                   )
                        break;
                    if (!CheckAdd(
                            22,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.OrganizationSchemeSteps,
                            () => dbContext.Organizationschemesteps
                                .Join(schemes, ss => ss.OrganizationschemeId, s => s.Id, (ss, s) => ss)
                                .Where(ss => !ss.Archived)
                                .ToList()
                        )
                    )
                        break;
                    if (!CheckAdd(
                            23,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.Graphics,
                             () => dbContext.GraphicsData.Where(g =>
                                    g.OrganizationId == project.OrganizationId
                                    && !g.Archived
                                    && (
                                        g.ResourceType == "category"
                                        || (g.ResourceType == "section" && exportedSectionIds.Contains(g.ResourceId))
                                        || (g.ResourceType == "passage" && exportedPassageIds.Contains(g.ResourceId))
                                    )
                             ).ToList()
                        )
                    )
                        break;
                    if (!CheckAdd(
                            24,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.OrganizationBibles,
                             () => dbContext.OrganizationbiblesData.Where(om => om.OrganizationId == project.OrganizationId && !om.Archived).ToList()
                        )
                    )
                        break;
                    if (!CheckAdd(
                            25,
                            dtBail,
                            start,
                            ref startNext,
                            zipArchive,
                            Tables.Bibles,
                             () => orgBibles.ToList()
                        ))
                        break;
                    //Now I need the media list of just those files to download...
                    //pick just the highest version media per passage (vernacular only) for eaf (TODO: what about bt?!)
                    //IQueryable<Mediafile> vernmediafiles =
                    //    from m in attachedmediafiles
                    //    where m.ArtifactTypeId == null
                    //    group m by m.PassageId into grp
                    //    select grp.OrderByDescending(m => m.VersionNumber).FirstOrDefault();

                    //if (!AddMediaEaf(20, dtBail, ref startNext, zipArchive, vernmediafiles.ToList(), null))
                    //    break;
                    //last step (was eaf): the media manifest. ProjectMedia can be slow, so give it its own call if we're out of time
                    if (startNext <= LAST_ADD)
                    {
                        if (DateTime.Now > dtBail && startNext != start)
                            break;
                        AddAttachedMedia(zipArchive, [.. AttachedMedia(mediafiles())], null);
                        startNext++;
                    }
                } while (false);
            }
            Fileresponse response = WriteMemoryStream(ms, fileName, startNext, ext);
            if (startNext == LAST_ADD + 1)
            {   //add the mediafiles
                _ = _SQSService.SendExportMessage(project.Id, ExportFolder, fileName + ext, 0);
            }
            return response;
        }

        public Fileresponse ImportFileURL(string sFile)
        {
            string extension = Path.GetExtension(sFile);
            string ContentType = "application/" + extension[1..];
            // Project project = dbContext.Projects.Where(p => p.Id == id).First();
            string fileName = string.Format(
                "{0}_{1}{2}",
                FileName.CleanFileName(Path.GetFileNameWithoutExtension(sFile)),
                DateTime.Now.Ticks,
                extension
            );
            //get a signed url for it now
            return new Fileresponse()
            {
                Message = fileName,
                FileURL = _S3Service.SignedUrlForPut(fileName, ImportFolder, ContentType).Message,
                Status = System.Net.HttpStatusCode.OK,
                ContentType = ContentType,
            };
        }

        private string ProjectDeletedReport(Project project)
        {
            return ChangesReport("project", "\"deleted\"", Serialize(project));
        }

        private string Serialize<TResource>(TResource m) where TResource : class, IIdentifiable<int>
        {
            return SerializerHelpers.ResourceToJson(
                m,
                _resourceGraph,
                _options,
                _resourceDefinitionAccessor,
                _metaBuilder
            );
        }

        private static string ChangesReport(string type, string online, string imported)
        {
            return "{\"type\":\""
                + type
                + "\", \"online\": "
                + online
                + ", \"imported\": "
                + imported
                + "}";
        }

        private string UserChangesReport(User online, User imported)
        {
            return ChangesReport(Tables.ToType(Tables.Users), Serialize(online), Serialize(imported));
        }

        private string SectionChangesReport(Section online, Section imported)
        {
            return (online.EditorId != imported.EditorId && online.EditorId != null)
                || (online.TranscriberId != imported.TranscriberId && online.TranscriberId != null)
                || online.State != imported.State
                ? ChangesReport(Tables.ToType(Tables.Sections), Serialize(online), Serialize(imported))
                : "";
        }

        private string PassageChangesReport(Passage online, Passage imported)
        {
            return online.StepComplete != imported.StepComplete
                ? ChangesReport(Tables.ToType(Tables.Passages), Serialize(online), Serialize(imported))
                : "";
        }

        private string MediafileChangesReport(Mediafile online, Mediafile imported)
        {
            if (online.Transcription != (imported.Transcription ?? online.Transcription) && online.Transcription != null)
            {
                Mediafile copy = (Mediafile)online.ShallowCopy();
                copy.AudioUrl = "";
                return ChangesReport(Tables.ToType(Tables.Mediafiles), Serialize(copy), Serialize(imported));
            }
            return "";
        }

        private string DiscussionChangesReport(Discussion online, Discussion imported)
        {
            return online.ArtifactCategoryId != imported.ArtifactCategoryId
                || online.GroupId != imported.GroupId
                || online.Resolved != imported.Resolved
                ? ChangesReport(Tables.ToType(Tables.Discussions), Serialize(online), Serialize(imported))
                : "";
        }

        private string CommentChangesReport(Comment online, Comment imported)
        {
            return online.CommentText != imported.CommentText
                || online.MediafileId != imported.MediafileId
                ? ChangesReport(Tables.ToType(Tables.Comments), Serialize(online), Serialize(imported))
                : "";
        }

        private string GrpMemChangesReport(Groupmembership online, Groupmembership imported)
        {
            return online.FontSize != imported.FontSize
                ? ChangesReport(Tables.ToType(Tables.GroupMemberships), Serialize(online), Serialize(imported))
                : "";
        }
        private static Fileresponse FileNotFound(string sFile)
        {
            return new Fileresponse()
            {
                Message = "File not found",
                FileURL = sFile,
                Status = HttpStatusCode.NotFound
            };
        }

        private static bool IsDirectSyncArchive(ZipArchive archive)
        {
            return archive.Entries.Any(e =>
                e.FullName.Equals("SILTranscriber", StringComparison.OrdinalIgnoreCase)
                || e.FullName.Equals("Version", StringComparison.OrdinalIgnoreCase)
                || e.FullName.StartsWith("data/", StringComparison.OrdinalIgnoreCase));
        }

        public async Task<Fileresponse> ImportSyncFileAsync(string sFile, int fileIndex, int start)
        {
            //give myself 20 seconds to get as much as I can...
            DateTime dtBail = DateTime.Now.AddSeconds(20);
            S3Response response = await _S3Service.ReadObjectDataAsync(sFile, "imports");
            if (response.FileStream == null)
                return FileNotFound(sFile);
            ZipArchive archive = new(response.FileStream);

            if (IsDirectSyncArchive(archive))
            {
                Fileresponse fr = await ProcessSyncFileAsync(archive, 0, sFile, start, dtBail);
                fr.Startindex = string.Format("0/{0}", fr.Startindex);
                return fr;
            }

            List<string> report = [];
            List<string> errors = [];
            string startIndex = "0/0";
            for (int ix = fileIndex; ix < archive.Entries.Count; ix++)
            {
                ZipArchiveEntry entry = archive.Entries[ix];
                ZipArchive zipEntry = new(entry.Open());
                Fileresponse fr = await ProcessSyncFileAsync(zipEntry, 0, entry.Name, start, dtBail);
                if (fr.Status is HttpStatusCode.OK or HttpStatusCode.PartialContent)
                { //remove beginning and ending brackets
                    string msg = fr.Message.StartsWith('[')
                        ? fr.Message[1..^1]  //.Substring(1, fr.Message.Length - 2)
                        : fr.Message;
                    report.Add(msg);
                }
                else
                {
                    errors.Add(JsonSerializer.Serialize(fr));
                }
                if (fr.Status == HttpStatusCode.PartialContent)
                {
                    startIndex = string.Format("{0}/{1}", ix, fr.Startindex);
                    break;
                }
            }
            _ = report.RemoveAll(s => s.Length == 0);
            _ = errors.RemoveAll(s => s.Length == 0);
            return errors.Count > 0
                ? ErrorResponse(
                    "{\"errors\": ["
                        + string.Join(",", errors)
                        + "], \"report\": ["
                        + string.Join(", ", report)
                        + "]}",
                    sFile
                )
                : new Fileresponse()
                {
                    Message = "[" + string.Join(",", report) + "]",
                    FileURL = sFile,
                    Status = startIndex == "0/0" ? HttpStatusCode.OK : HttpStatusCode.PartialContent,
                    ContentType = "application/itf",
                    Startindex = startIndex
                };
        }

        public async Task<Fileresponse> ImportSyncFileAsync(int projectId, string sFile, int start)
        {
            //give myself 20 seconds to get as much as I can...
            DateTime dtBail = DateTime.Now.AddSeconds(20);
            S3Response response = await _S3Service.ReadObjectDataAsync(sFile, "imports");
            if (response.FileStream == null)
                return FileNotFound(sFile);
            ZipArchive archive = new(response.FileStream);
            return await ProcessSyncFileAsync(archive, projectId, sFile, start, dtBail);
        }
        //DEPRECATED!!
        public async Task<Fileresponse> ImportCopyFileAsyncDeprecated(bool neworg, string sFile)
        {
            S3Response response = await _S3Service.ReadObjectDataAsync(sFile, "imports");
            if (response.FileStream == null)
                return FileNotFound(sFile);
            ZipArchive archive = new(response.FileStream);
            return await ProcessImportDeprecatedCopyFileAsync(archive, neworg, sFile);
        }
        public async Task<Fileresponse> ImportCopyProjectAsyncDeprecated(bool neworg, int projectId, int start, string? newProjId)
        {
            Project? sourceproject = dbContext.Projects.FirstOrDefault(p => p.Id==projectId);
            return sourceproject == null
                ? ErrorResponse("Project not found", projectId.ToString())
                : await ProcessImportCopyProjectDeprecatedAsync(sourceproject, neworg, start, newProjId);
        }
        public async Task<Fileresponse> ImportCopyProjectAsync(int orgid, int projectId, int start, string? mapKey)
        {
            Project? sourceproject = dbContext.Projects.FirstOrDefault(p => p.Id==projectId);
            return sourceproject == null
                ? ErrorResponse("Project not found", projectId.ToString())
                : await ProcessImportCopyProjectAsync(sourceproject, orgid, start, mapKey);
        }
        public async Task<Fileresponse> ImportCopyFileIntoOrgAsync(int org, string sFile, int start, string? mapKey)
        {
            //each call only needs a few entries - read them with byte ranges instead of downloading the whole .ptf every call
            S3Response response = await _S3Service.ReadObjectDataAsync(sFile, "imports", rangeRead: true);
            if (response.FileStream == null)
                return FileNotFound(sFile);
            using ZipArchive archive = new(response.FileStream);
            return await ProcessImportCopyFileAsync(archive, org, sFile, start, mapKey);

        }
        private static Fileresponse ProjectDeletedResponse(string msg, string sFile)
        {
            return ErrorResponse(msg, sFile, System.Net.HttpStatusCode.MovedPermanently);
        }

        private static Fileresponse NotCurrentProjectResponse(string msg, string sFile)
        {
            return ErrorResponse(msg, sFile, System.Net.HttpStatusCode.NotAcceptable);
        }

        private static Fileresponse ErrorResponse(
            string msg,
            string sFile,
            HttpStatusCode status = System.Net.HttpStatusCode.UnprocessableEntity
        )
        {
            string ext = Path.GetExtension(sFile);
            string contentType = ext.Length > 1 ? string.Concat("application/", ext[1..]) : "application/json";
            return new Fileresponse()
            {
                Message = msg,
                FileURL = sFile,
                Status = status,
                ContentType = contentType,
                Startindex = ""
            };
        }

        private async Task CopyMediaFile(string originalS3File, Mediafile m, ZipArchive archive)
        {
            ZipArchiveEntry? f = archive.Entries
                .Where(e => e.Name == originalS3File)
                .FirstOrDefault();
            f ??= archive.Entries
                .Where(e => e.Name == m.OriginalFile)
                .FirstOrDefault();

            if (f != null && m.S3File != null)
            {
                using Stream s = f.Open();
                using MemoryStream ms = new();
                s.CopyTo(ms);
                ms.Position = 0; // rewind
                S3Response response = await _S3Service.UploadFileAsync(
                    ms,
                    true,
                    m.S3File ?? "",
                    mediaService.DirectoryName(m)
                );
                m.AudioUrl = _S3Service
                    .SignedUrlForGet(
                        m.S3File ?? "",
                        mediaService.DirectoryName(m),
                        m.ContentType ?? ""
                    )
                    .Message;
            }
        }

        //Live recordings in the plan for these offline ids, in one query: offline id -> lowest live id
        private Dictionary<string, int> PlanMediaByOfflineId(int planId, IEnumerable<string?> offlineIds)
        {
            List<string> ids = [.. offlineIds.Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).Distinct()];
            return ids.Count == 0 ? [] : dbContext.Mediafiles
                .Where(m => !m.Archived && m.PlanId == planId && m.OfflineId != null && ids.Contains(m.OfflineId))
                .Select(m => new { m.OfflineId, m.Id })
                .ToList()
                .GroupBy(m => m.OfflineId!)
                .ToDictionary(g => g.Key, g => g.Min(m => m.Id));
        }

        //Live recordings anywhere in the org for these offline ids, in one query: offline id -> lowest live id
        private Dictionary<string, int> OrgMediaByOfflineId(int orgId, IEnumerable<string?> offlineIds)
        {
            List<string> ids = [.. offlineIds.Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).Distinct()];
            return ids.Count == 0 ? [] : dbContext.Mediafiles
                .Where(m => !m.Archived && m.Plan!.Project.OrganizationId == orgId && m.OfflineId != null && ids.Contains(m.OfflineId))
                .Select(m => new { m.OfflineId, m.Id })
                .ToList()
                .GroupBy(m => m.OfflineId!)
                .ToDictionary(g => g.Key, g => g.Min(m => m.Id));
        }

        //Offline references resolve to recordings in the plan being imported (every project has one plan).
        //Project copy reuses OfflineId (the source row id) in every copied plan, so matching outside the plan could pick
        //another project's recording. Each step loads only pending rows with a live candidate in the plan (EXISTS in sql),
        //so references for other projects, or that can't resolve, aren't rescanned when a resumed import reruns this.
        //A discussion, or a comment on a discussion without a recording, has no plan of its own: it only resolves if no
        //other plan has a live recording with that OfflineId - otherwise the plan that happened to run this would claim it.
        //Ambiguous rows stay pending and untouched, so a later import can reconsider them.
        //Releases and key-term targets are for the whole org: they resolve to a recording anywhere in the plan's org.
        //Queries are tracked, so SaveChanges writes only rows that were resolved (no DateUpdated bump on the rest).
        private bool UpdateOfflineIds(DateTime dtBail, int planId)
        {
            if (DateTime.Now > dtBail)
                return false;
            if (planId <= 0)
                return true;
            int orgId = dbContext.Plans.Where(p => p.Id == planId).Select(p => p.Project.OrganizationId).FirstOrDefault();

            /* fix discussion recording ids - a pending discussion has no plan of its own (its recording is what's missing),
               so it only resolves when no other plan has a live recording with that OfflineId */
            List<Discussion> discussions = [.. dbContext.Discussions.Where(
                d => d.MediafileId == null && d.OfflineMediafileId != null && !d.Archived
                    && dbContext.Mediafiles.Any(m => !m.Archived && m.PlanId == planId && m.OfflineId == d.OfflineMediafileId)
                    && !dbContext.Mediafiles.Any(m => !m.Archived && m.PlanId != planId && m.OfflineId == d.OfflineMediafileId)
            )];
            Dictionary<string, int> media = PlanMediaByOfflineId(planId, discussions.Select(d => d.OfflineMediafileId));
            foreach (Discussion d in discussions)
            {
                if (media.TryGetValue(d.OfflineMediafileId!, out int id))
                {
                    d.MediafileId = id;
                    d.LastModifiedOrigin = "electron";
                    d.DateUpdated = DateTime.UtcNow;
                }
            }
            _ = dbContext.SaveChanges();
            if (DateTime.Now > dtBail)
                return false;

            /* fix comment discussion ids - matched by OfflineId */
            List<Comment> comments = [.. dbContext.Comments.Where(
                c => c.DiscussionId == null && c.OfflineDiscussionId != null
                    && dbContext.Discussions.Any(d => !d.Archived && d.OfflineId == c.OfflineDiscussionId)
            )];
            List<string> offlineDiscussionIds = [.. comments.Select(c => c.OfflineDiscussionId!).Distinct()];
            Dictionary<string, int> discussionByOfflineId = offlineDiscussionIds.Count == 0 ? [] : dbContext.Discussions
                .Where(d => !d.Archived && d.OfflineId != null && offlineDiscussionIds.Contains(d.OfflineId))
                .Select(d => new { d.OfflineId, d.Id })
                .ToList()
                .GroupBy(d => d.OfflineId!)
                .ToDictionary(g => g.Key, g => g.Min(d => d.Id));
            foreach (Comment c in comments)
            {
                if (discussionByOfflineId.TryGetValue(c.OfflineDiscussionId!, out int discussionId))
                {
                    c.DiscussionId = discussionId;
                    c.LastModifiedOrigin = "electron";
                    c.DateUpdated = DateTime.UtcNow;
                }
            }
            _ = dbContext.SaveChanges();
            if (DateTime.Now > dtBail)
                return false;

            /* fix comment recording ids - skip comments whose discussion's recording is in another plan */
            comments = [.. dbContext.Comments.Where(
                c => c.OfflineMediafileId != null
                    && !dbContext.Discussions.Any(d => d.Id == c.DiscussionId && d.Mediafile != null && d.Mediafile.PlanId != planId)
                    && dbContext.Mediafiles.Any(m => !m.Archived && m.PlanId == planId && m.OfflineId == c.OfflineMediafileId)
                    //the discussion's recording puts it in this plan, or no other plan could claim it
                    && (dbContext.Discussions.Any(d => d.Id == c.DiscussionId && d.Mediafile != null && d.Mediafile.PlanId == planId)
                        || !dbContext.Mediafiles.Any(m => !m.Archived && m.PlanId != planId && m.OfflineId == c.OfflineMediafileId))
            )];
            media = PlanMediaByOfflineId(planId, comments.Select(c => c.OfflineMediafileId));
            foreach (Comment c in comments)
            {
                if (media.TryGetValue(c.OfflineMediafileId!, out int id))
                {
                    c.OfflineMediafileId = null;
                    c.MediafileId = id;
                    c.LastModifiedOrigin = "electron";
                    c.DateUpdated = DateTime.UtcNow;
                }
            }
            _ = dbContext.SaveChanges();
            if (DateTime.Now > dtBail)
                return false;

            /* fix source media ids - recordings in this plan, source in this plan */
            List<Mediafile> mediafiles = [.. dbContext.Mediafiles.Where(
                c => c.PlanId == planId && c.SourceMediaId == null && c.OfflineSourceMediaId != null && !c.Archived
                    && dbContext.Mediafiles.Any(sm => !sm.Archived && sm.PlanId == planId && sm.OfflineId == c.OfflineSourceMediaId)
            )];
            media = PlanMediaByOfflineId(planId, mediafiles.Select(m => m.OfflineSourceMediaId));
            foreach (Mediafile m in mediafiles)
            {
                if (media.TryGetValue(m.OfflineSourceMediaId!, out int id))
                {
                    m.SourceMediaId = id;
                    m.LastModifiedOrigin = "electron";
                    m.DateUpdated = DateTime.UtcNow;
                }
            }
            _ = dbContext.SaveChanges();
            if (DateTime.Now > dtBail)
                return false;

            /* fix intellectual property release ids - in the plan's organization */
            //releases and key-term targets are for the whole org: resolve to a recording anywhere in the plan's org
            List<Intellectualproperty> ips = [.. dbContext.IntellectualPropertys.Where(
                c => c.OfflineMediafileId != null && c.OrganizationId == orgId
                    && dbContext.Mediafiles.Any(m => !m.Archived && m.OfflineId == c.OfflineMediafileId && m.Plan!.Project.OrganizationId == orgId)
            )];
            media = OrgMediaByOfflineId(orgId, ips.Select(c => c.OfflineMediafileId));
            foreach (Intellectualproperty c in ips)
            {
                if (media.TryGetValue(c.OfflineMediafileId!, out int id))
                {
                    c.OfflineMediafileId = null;
                    c.ReleaseMediafileId = id;
                    c.LastModifiedOrigin = "electron";
                    c.DateUpdated = DateTime.UtcNow;
                }
            }
            /* fix Orgkeytermtarget ids - in the plan's organization */
            List<Orgkeytermtarget> ktts = [.. dbContext.Orgkeytermtargets.Where(
                c => c.OfflineMediafileId != null && c.OrganizationId == orgId
                    && dbContext.Mediafiles.Any(m => !m.Archived && m.OfflineId == c.OfflineMediafileId && m.Plan!.Project.OrganizationId == orgId)
            )];
            media = OrgMediaByOfflineId(orgId, ktts.Select(c => c.OfflineMediafileId));
            foreach (Orgkeytermtarget c in ktts)
            {
                if (media.TryGetValue(c.OfflineMediafileId!, out int id))
                {
                    c.OfflineMediafileId = null;
                    c.MediafileId = id;
                    c.LastModifiedOrigin = "electron";
                    c.DateUpdated = DateTime.UtcNow;
                }
            }
            _ = dbContext.SaveChanges();
            return true;
        }

        private int CompareMediafilesByArtifactTypeVersionDate(Mediafile a, Mediafile b)
        {
            int compareType = Nullable.Compare(a.ArtifactTypeId, b.ArtifactTypeId);
            return compareType != 0
                ? compareType
                : a.ArtifactTypeId == null ?
                Nullable.Compare(a.VersionNumber, b.VersionNumber) :
                Nullable.Compare(a.DateUpdated, b.DateUpdated);
        }
        private int? ValidArtifactCategory(int? categoryid) { return dbContext.Artifactcategorys.FirstOrDefault(c => c.Id == categoryid)?.Archived ?? true ? null : categoryid == 0 ? 1 : categoryid; }

        private void UpdateDiscussion(
            Discussion existing,
            Discussion importing,
            DateTime sourceDate,
            List<string> report
        )
        {
            if (!existing.Archived &&
                (existing.Subject != importing.Subject
                || existing.MediafileId != importing.MediafileId
                || existing.ArtifactCategoryId != importing.ArtifactCategoryId
                || existing.Resolved != importing.Resolved
                || existing.GroupId != importing.GroupId
                || existing.UserId != importing.UserId)
            )
            {
                if (existing.DateUpdated > sourceDate)
                    report.Add(DiscussionChangesReport(existing, importing));
                existing.Subject = importing.Subject;
                existing.ArtifactCategoryId = ValidArtifactCategory(importing.ArtifactCategoryId);
                existing.GroupId = CheckValidId(importing.GroupId);
                existing.Resolved = importing.Resolved;
                existing.UserId = CheckValidId(importing.UserId);
                existing.MediafileId = CheckValidId(importing.MediafileId);
                existing.OfflineMediafileId = importing.OfflineMediafileId;
                existing.LastModifiedBy = CheckValidId(importing.LastModifiedBy);
                existing.LastModifiedByUser = importing.LastModifiedByUser;
                existing.DateUpdated = DateTime.UtcNow;
                _ = dbContext.Discussions.Update(existing);
            }
        }

        private void UpdateComment(
            Comment existing,
            Comment importing,
            DateTime sourceDate,
            List<string> report
        )
        {

            if (
                existing.CommentText != importing.CommentText
                || existing.MediafileId != importing.MediafileId
                 || existing.Visible != importing.Visible
            )
            {
                if (existing.DateUpdated > sourceDate)
                    report.Add(CommentChangesReport(existing, importing));
                existing.CommentText = importing.CommentText;
                existing.MediafileId = importing.MediafileId;
                existing.OfflineMediafileId = importing.OfflineMediafileId;
                existing.OfflineDiscussionId = importing.OfflineDiscussionId;
                existing.Visible = importing.Visible;
                existing.DateUpdated = DateTime.UtcNow;
                existing.Archived = false;
                existing.LastModifiedByUser = importing.LastModifiedByUser;
                _ = dbContext.Comments.Update(existing);
            }
        }

        private void UpdateMediafile(
            Mediafile existing,
            Mediafile importing,
            DateTime sourceDate,
            List<string> report
        )
        {
            if (
                !existing.Archived
                && (
                    existing.Transcription != importing.Transcription
                    || existing.Transcriptionstate != importing.Transcriptionstate
                    || existing.Segments != importing.Segments
                    || existing.SourceMediaId != importing.SourceMediaId
                    || existing.OfflineSourceMediaId != (importing.OfflineSourceMediaId ?? importing.SourceMediaOfflineId)
                    || existing.SourceSegments != importing.SourceSegments
                    || existing.VersionNumber != importing.VersionNumber
                    || existing.Topic != importing.Topic
                )
            )
            {
                if (existing.DateUpdated > sourceDate)
                    report.Add(MediafileChangesReport(existing, importing));
                existing.Link = importing.Link != null ? importing.Link : false;
                existing.Position = importing.Position;
                existing.RecordedbyUser = importing.RecordedbyUser;
                existing.PerformedBy = importing.PerformedBy;
                existing.Segments = importing.Segments;
                existing.SourceSegments = importing.SourceSegments;
                existing.OfflineSourceMediaId = importing.OfflineSourceMediaId ?? importing.SourceMediaOfflineId;
                existing.Topic = importing.Topic;
                existing.Transcription = importing.Transcription ?? existing.Transcription;
                if (importing.Transcriptionstate != null) //from old desktop
                    existing.Transcriptionstate = importing.Transcriptionstate;
                existing.LastModifiedBy = importing.LastModifiedBy;
                existing.LastModifiedByUser = importing.LastModifiedByUser;
                existing.VersionNumber = importing.VersionNumber;
                existing.DateUpdated = DateTime.UtcNow;
                _ = dbContext.Mediafiles.Update(existing);
            }
        }
        private static bool IsNumber(string? s)
        {
            return int.TryParse(s, out _);
        }
        private string GetRelationshipId<TResource>(ResourceObject ro, string relationship)
            where TResource : class, IIdentifiable
        {
            ResourceType resourceType = _resourceGraph.GetResourceType<TResource>();
            IReadOnlyCollection<RelationshipAttribute>? rels = resourceType.Relationships;
            RelationshipAttribute? myTypeRelationship = rels.FirstOrDefault(
                        r => r.PublicName == relationship
                    );
            if (ro.Relationships == null)
                return "";
            KeyValuePair<string, RelationshipObject?> row = ro.Relationships.Where(
                        rel => rel.Key == relationship
                    ).FirstOrDefault();
            return row.Value?.Data.SingleValue?.Id ?? "";
        }
        private static string GetAttributeId(ResourceObject ro, params string[] attributeNames)
        {
            if (ro.Attributes == null)
                return "";
            foreach (string attributeName in attributeNames)
            {
                if (!ro.Attributes.TryGetValue(attributeName, out object? rawId))
                    continue;
                return rawId switch
                {
                    JsonElement idElement when idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt32(out int idNum) => idNum.ToString(),
                    JsonElement idElement when idElement.ValueKind == JsonValueKind.String => idElement.GetString() ?? "",
                    _ => rawId?.ToString() ?? ""
                };
            }
            return "";
        }
        private string GetRelationshipOrAttributeId<TResource>(ResourceObject ro, string relationship, params string[] attributeNames)
            where TResource : class, IIdentifiable
        {
            string id = GetRelationshipId<TResource>(ro, relationship);
            return string.IsNullOrEmpty(id) ? GetAttributeId(ro, attributeNames) : id;
        }
        private TResource ResourceObjectToResource<TResource>(ResourceObject ro, TResource s, string mapKey = "")
            where TResource : class, IIdentifiable
        {
            ResourceType resourceType = _resourceGraph.GetResourceType<TResource>();
            IReadOnlyCollection<AttrAttribute>? attrs = resourceType.Attributes;
            IReadOnlyCollection<RelationshipAttribute>? rels = resourceType.Relationships;

            if (mapKey == "" && IsNumber(ro.Id))
                s.StringId = ro.Id;

            // Track which *-id attributes were set from the attributes section
            HashSet<string> processedIdAttributes = new (StringComparer.Ordinal);

            if (ro.Attributes != null)
                foreach (KeyValuePair<string, object?> row in ro.Attributes)
                {
                    AttrAttribute? myTypeAttribute = attrs.FirstOrDefault(
                        a => a.PublicName == row.Key
                    );
                    myTypeAttribute ??= attrs.FirstOrDefault(a => a.PublicName == row.Key.CamelToKebab());

                    if (myTypeAttribute != null && row.Value != null && myTypeAttribute.Property.CanWrite)
                    {
                        object? value = ((JsonElement)row.Value).Deserialize(
                            myTypeAttribute.Property.PropertyType
                        );
                        //required (int) ids too - e.g. sectionresource.section-id, whose relationship isn't in the file
                        bool nullableId = myTypeAttribute.Property.PropertyType == typeof(int?);
                        bool isIdAttribute = (nullableId || myTypeAttribute.Property.PropertyType == typeof(int))
                            && myTypeAttribute.PublicName.EndsWith("-id", StringComparison.Ordinal);
                        if (isIdAttribute)
                        {
                            if (value is int mappedIdCandidate)
                            {
                                if (mappedIdCandidate < 0 && nullableId)
                                    value = null;
                                if (!string.IsNullOrEmpty(mapKey) && mappedIdCandidate > 0)
                                {
                                    string relationshipName = myTypeAttribute.PublicName[..^3];
                                    RelationshipAttribute? relationshipAttribute = rels.FirstOrDefault(r => r.PublicName == relationshipName);
                                    if (relationshipAttribute == null && relationshipName == "last-modified-by")
                                        relationshipAttribute = rels.FirstOrDefault(r => r.PublicName == "last-modified-by-user");
                                    if (relationshipAttribute != null)
                                    {
                                        int? mappedId = GetMappedId(relationshipAttribute.Property.PropertyType.Name, mapKey, mappedIdCandidate.ToString());
                                        value = mappedId > 0 ? mappedId : nullableId ? null : 0;
                                    }
                                }
                            }
                            processedIdAttributes.Add(myTypeAttribute.PublicName);
                        }
                        else if (value is DateTime)
                            value = ((DateTime)value).SetKindUtc();

                        myTypeAttribute.SetValue(s, value);
                    }
                }
            if (ro.Id != null)
            {
                AttrAttribute? offlineIdAttribute = attrs.FirstOrDefault(
                        a => a.PublicName == "offline-id");
                offlineIdAttribute?.SetValue(s, ro.Id);
            }
            if (ro.Relationships != null)
                foreach (
                    KeyValuePair<string, RelationshipObject?> row in ro.Relationships.Where(
                        rel => rel.Value?.Data.SingleValue != null
                    )
                )
                {
                    RelationshipAttribute? myTypeRelationship = rels.FirstOrDefault(
                        r => r.PublicName == row.Key
                    );
                    myTypeRelationship ??= rels.FirstOrDefault(
                        r => r.PublicName == row.Key.CamelToKebab()
                    );
                    if (myTypeRelationship != null)
                    {
                        string oldIdStr = row.Value?.Data.SingleValue?.Id??"";

                        // Check if the *-id attribute was already processed in the attributes section
                        string idAttributeName = myTypeRelationship.PublicName + "-id";
                        if (idAttributeName == "last-modified-by-user-id")
                            idAttributeName = "last-modified-by";
                        bool idAlreadyProcessed = processedIdAttributes.Contains(idAttributeName);

                        int id = 0;
                        if (!idAlreadyProcessed)
                        {
                            // Only map from relationship if the *-id attribute wasn't in the attributes section
                            bool isNum = int.TryParse(oldIdStr, out int oldid);
                            id = !string.IsNullOrEmpty(mapKey) && !string.IsNullOrEmpty(oldIdStr)
                                ? GetMappedId(myTypeRelationship.Property.PropertyType.Name, mapKey, oldIdStr) ?? 0
                                : oldid;
                        }
                        else
                        {
                            // The id was already looked up and mapped in the attributes section, get it from there
                            AttrAttribute? myIdAttribute = attrs.FirstOrDefault(
                                a => a.PublicName == idAttributeName);
                            if (myIdAttribute != null && myIdAttribute.GetValue(s) is int idValue)
                                id = idValue;
                        }

                        AttrAttribute? offlineAttribute = attrs.FirstOrDefault(
                            a => a.PublicName == "offline-" + myTypeRelationship.PublicName + "-id");
                        if (offlineAttribute != null && mapKey != "")
                            offlineAttribute?.SetValue(s, oldIdStr);
                        AttrAttribute? myIdAttribute2 = attrs.FirstOrDefault(
                        a => a.PublicName == myTypeRelationship.PublicName + "-id");
                        if (myIdAttribute2 == null && myTypeRelationship.PublicName == "last-modified-by-user")
                            myIdAttribute2 = attrs.FirstOrDefault(a => a.PublicName == "last-modified-by");
                        try
                        {
                            object? p = null;
                            if (id > 0)
                                p = dbContext.Find(myTypeRelationship.Property.PropertyType, id);

                            if (p != null)
                                myTypeRelationship.SetValue(s, p);
                            else
                                id = 0;
                        }
                        catch (Exception e)
                        {
                            Logger.LogError("unable to find {r} with id {id} oldid {oldid} {e}", myTypeRelationship.PublicName, id, oldIdStr, e);
                            id = 0;
                        }
                        if (myIdAttribute2 != null)
                            if (id > 0)
                                myIdAttribute2.SetValue(s, id);
                            else
                                myIdAttribute2.SetValue(s, null);

                    }
                }
            return s;
        }

        private static string ProperCase(string snake)
        {
            while (snake.IndexOf('-') > 0)
            {
                int ix = snake.IndexOf('-');
                snake = string.Concat(
                    snake.AsSpan(0, ix),
                    snake.Substring(ix + 1, 1).ToUpper(),
                    snake.AsSpan(ix + 2)
                );
            }
            return string.Concat(snake[..1].ToUpper(), snake.AsSpan(1));
        }
        private Project? ReadFileProject(ZipArchive archive)
        {
            IJsonApiOptions options = new JsonApiOptions();
            ZipArchiveEntry? projectsEntry = archive.GetEntry("data/D_projects.json");
            if (projectsEntry == null)
                return null;
            string json = new StreamReader(projectsEntry.Open()).ReadToEnd();

            Document? doc = JsonSerializer.Deserialize<Document>(
                    json,
                    options.SerializerReadOptions
                );
            ResourceObject? fileproject = doc?.Data.SingleValue ?? (doc?.Data.ManyValue?[0]);

            return fileproject == null ? null : ResourceObjectToResource(fileproject, new Project());
        }
        //The plan a sync file's rows belong to: the ITF file is one project, and every project has one plan.
        //Uses the project id as written in the file, not GetFileProject, which treats a project whose name or org
        //changed on the server (ex. a rename) as new (id 0) - its rows still import under the real id.
        private int SyncFilePlanId(ZipArchive archive)
        {
            int projectId = ReadFileProject(archive)?.Id ?? 0;
            return projectId <= 0 ? 0 : dbContext.Plans
                .Where(p => p.ProjectId == projectId && !p.Archived && !p.Project.Archived)
                .Select(p => p.Id).FirstOrDefault();
        }
        private Project? GetFileProject(ZipArchive archive)
        {
            Project? fileproject = ReadFileProject(archive);
            if (fileproject == null)
                return null;
            //is it from our db?
            if (fileproject.Id > 0)
            {
                Project? project = dbContext.Projects
                .FirstOrDefault(p => p.Id == fileproject.Id);
                //verify the other fields are the same
                if (project == null ||
                    project.Name != fileproject.Name ||
                    project.OrganizationId != fileproject.OrganizationId)
                    fileproject.Id = 0; //treat as new
            }
            return fileproject;
        }
        private Organization? ReadFileOrganization(ZipArchive archive)
        {
            IJsonApiOptions options = new JsonApiOptions();
            ZipArchiveEntry? orgsEntry = archive.GetEntry("data/B_organizations.json");
            if (orgsEntry == null)
                return null;
            string json = new StreamReader(orgsEntry.Open()).ReadToEnd();

            Document? doc = JsonSerializer.Deserialize<Document>(
                    json,
                    options.SerializerReadOptions
                );
            ResourceObject? fileorg = doc?.Data.SingleValue ?? (doc?.Data.ManyValue?[0]);

            return fileorg == null ? null : ResourceObjectToResource(fileorg, new Organization());
        }
        private static Dictionary<string, ResourceObject> ReadFileArtifactCategories(ZipArchive archive)
        {
            Dictionary<string, ResourceObject> acs = [];
            IJsonApiOptions options = new JsonApiOptions();
            ZipArchiveEntry? orgsEntry = archive.GetEntry("data/C_artifactcategorys.json");
            if (orgsEntry == null)
                return acs;
            string json = new StreamReader(orgsEntry.Open()).ReadToEnd();

            Document? doc = JsonSerializer.Deserialize<Document>(
                    json,
                    options.SerializerReadOptions
                );
            IList<ResourceObject>? lst = doc?.Data.ManyValue;
            if (lst is null)
                return acs;
            for (int ix = 0; ix < lst.Count; ix++)
            {
                ResourceObject ro = lst[ix];
                if (!string.IsNullOrEmpty(ro.Id))
                    acs[ro.Id] = ro;
            }

            return acs;
        }

        private int UpdateUsers(IList<ResourceObject> lst, int startId, DateTime sourceDate, List<string> report, DateTime dtBail)
        {
            for (int lastIndex = startId; lastIndex < lst.Count; lastIndex++)
            {
                if (DateTime.Now > dtBail && lastIndex > startId) //at least do one
                    return lastIndex;
                ResourceObject ro = lst[lastIndex];
                User u = ResourceObjectToResource(ro, new User());
                User? user = dbContext.Users.Find(u.Id);
                if (
                    user != null
                    && !user.Archived
                    && user.DateUpdated != u.DateUpdated
                )
                {
                    if (
                        user.DateUpdated > sourceDate
                        && user.DateUpdated != u.DateUpdated
                    )
                        report.Add(UserChangesReport(user, u));

                    user.DigestPreference = u.DigestPreference;
                    user.FamilyName = u.FamilyName;
                    user.GivenName = u.GivenName;
                    user.Locale = u.Locale;
                    user.Name = u.Name;
                    user.NewsPreference = u.NewsPreference;
                    user.Phone = u.Phone;
                    user.Timezone = u.Timezone;
                    user.UILanguageBCP47 = u.UILanguageBCP47;
                    user.LastModifiedBy = u.LastModifiedBy;
                    user.LastModifiedByUser = u.LastModifiedByUser;
                    user.DateUpdated = DateTime.UtcNow;
                    user.HotKeys = u.HotKeys;
                    /* TODO: figure out if the avatar needs uploading */
                    _ = dbContext.Users.Update(user);
                }
            }
            return -1;
        }
        private int UpdateSections(IList<ResourceObject> lst, int startId, DateTime sourceDate, List<string> report, DateTime dtBail)
        {
            for (int lastIndex = startId; lastIndex < lst.Count; lastIndex++)
            {
                if (DateTime.Now > dtBail && lastIndex > startId)
                    return lastIndex;
                ResourceObject ro = lst[lastIndex];
                Section s = ResourceObjectToResource(ro, new Section());
                Section? section = dbContext.Sections.Find(s.Id);
                if (section != null && !section.Archived)
                {
                    if (section.DateUpdated > sourceDate)
                        report.Add(SectionChangesReport(section, s));

                    section.EditorId = s.Editor?.Id;
                    section.TranscriberId = s.Transcriber?.Id;
                    section.State = s.State;
                    section.LastModifiedBy = s.LastModifiedByUser?.Id;
                    section.LastModifiedByUser = s.LastModifiedByUser;
                    section.DateUpdated = DateTime.UtcNow;
                    _ = dbContext.Sections.Update(section);
                }
            }
            return -1;
        }
        private int UpdatePassages(IList<ResourceObject> lst, int startId, DateTime sourceDate, List<string> report, DateTime dtBail, int currentuser)
        {
            for (int lastIndex = startId; lastIndex < lst.Count; lastIndex++)
            {
                if (DateTime.Now > dtBail && lastIndex > startId)
                    return lastIndex;
                ResourceObject ro = lst[lastIndex];
                Passage p = ResourceObjectToResource(ro, new Passage());
                Passage? passage = dbContext.Passages.Find(p.Id);
                if (
                    passage != null
                    && !passage.Archived
                    && (
                        passage.StepComplete != p.StepComplete
                        || passage.State != p.State //we don't use passage state anymore
                    )
                )
                {
                    if (passage.DateUpdated > sourceDate)
                    {
                        report.Add(PassageChangesReport(passage, p));
                    }
                    passage.State = p.State; //backward compatibility
                    passage.StepComplete = p.StepComplete;
                    passage.LastModifiedBy = p.LastModifiedByUser?.Id;
                    passage.LastModifiedByUser = p.LastModifiedByUser;
                    passage.DateUpdated = DateTime.UtcNow;
                    _ = dbContext.Passages.Update(passage);
                    Passagestatechange psc =
                                            new()
                                            {
                                                Comments = "Imported", //TODO Localize
                                                DateCreated = passage.DateUpdated,
                                                DateUpdated = passage.DateUpdated,
                                                LastModifiedBy = currentuser,
                                                PassageId = passage.Id,
                                                State = passage.State ?? "",
                                            };
                    _ = dbContext.Passagestatechanges.Add(psc);
                }
            }
            return -1;
        }
        private int CreateOrUpdateDiscussions(IList<ResourceObject> lst, int startId, DateTime sourceDate, List<string> report, DateTime dtBail)
        {
            for (int lastIndex = startId; lastIndex < lst.Count; lastIndex++)
            {
                if (DateTime.Now > dtBail && lastIndex > startId)
                    return lastIndex;
                ResourceObject ro = lst[lastIndex];
                Discussion d = ResourceObjectToResource(ro, new Discussion());
                if (d.Id > 0)
                {
                    Discussion? discussion = dbContext.Discussions.Find(d.Id);
                    if (discussion != null)
                        UpdateDiscussion(discussion, d, sourceDate, report);
                }
                else
                {
                    //check if it's been uploaded another way (ie. itf and now we're itfs or vice versa)
                    Discussion? discussion = dbContext.Discussions
                                            .Where(x => x.OfflineId == d.OfflineId && !x.Archived)
                                            .FirstOrDefault();
                    if (discussion == null)
                    {
                        _ = dbContext.Discussions.Add(
                            new Discussion
                            {
                                ArtifactCategoryId = ValidArtifactCategory(d.ArtifactCategoryId),
                                MediafileId = CheckValidId(d.MediafileId),
                                OfflineId = d.OfflineId,
                                OfflineMediafileId = d.OfflineMediafileId,
                                OrgWorkflowStepId = d.OrgWorkflowStepId,
                                GroupId = d.Group?.Id,
                                Resolved = d.Resolved,
                                Segments = d.Segments,
                                Subject = d.Subject,
                                UserId = d.User?.Id,
                                LastModifiedBy = CheckValidId(d.LastModifiedBy),
                                LastModifiedByUser = d.LastModifiedByUser,
                                DateCreated = d.DateCreated,
                                DateUpdated = DateTime.UtcNow,
                            }
                        );
                    }
                    else
                    {
                        UpdateDiscussion(discussion, d, sourceDate, report);
                    }
                }
            }
            return -1;
        }
        private int CreateOrUpdateComments(IList<ResourceObject> lst, int startId, DateTime sourceDate, List<string> report, DateTime dtBail)
        {
            for (int lastIndex = startId; lastIndex < lst.Count; lastIndex++)
            {
                if (DateTime.Now > dtBail && lastIndex > startId)
                    return lastIndex;
                ResourceObject ro = lst[lastIndex];
                Comment c = ResourceObjectToResource(ro, new Comment());
                if (c.Id > 0)
                {
                    Comment? comment = dbContext.Comments.Find(c.Id);
                    if (comment != null)
                        UpdateComment(comment, c, sourceDate, report);
                }
                else
                {
                    //check if it's been uploaded another way (ie. itf and now we're itfs or vice versa)
                    Comment? comment = dbContext.Comments
                        .Where(x => x.OfflineId == c.OfflineId && !x.Archived)
                        .FirstOrDefault();
                    if (comment == null)
                    {
                        _ = dbContext.Comments.Add(
                            new Comment
                            {
                                OfflineId = c.OfflineId,
                                OfflineMediafileId = c.OfflineMediafileId,
                                OfflineDiscussionId = c.OfflineDiscussionId,
                                DiscussionId =
                                    c.DiscussionId == 0 ? null : c.DiscussionId,
                                CommentText = c.CommentText,
                                MediafileId = c.MediafileId,
                                LastModifiedBy = c.LastModifiedBy,
                                LastModifiedByUser = c.LastModifiedByUser,
                                DateCreated = c.DateCreated,
                                DateUpdated = DateTime.UtcNow,
                                Visible = c.Visible,
                            }
                        );
                        //mediafileid will be updated when mediafiles are processed if 0;
                    }
                    else
                        UpdateComment(comment, c, sourceDate, report);
                }
            }
            return -1;
        }
        private static int? CheckValidId(int? id)
        {
            return id <= 0 ? null : id;
        }
        private async Task<int> CreateOrUpdateMediafiles(List<Mediafile> lst, int startId, DateTime sourceDate, List<string> report, DateTime dtBail, ZipArchive archive)
        {
            for (int lastIndex = startId; lastIndex < lst.Count; lastIndex++)
            {
                if (DateTime.Now > dtBail && lastIndex > startId)
                    return lastIndex;
                Mediafile m = lst[lastIndex];
                Dictionary<int, int> passageVersions = [];
                Mediafile? mediafile;
                if (m.Id > 0)
                {
                    mediafile = dbContext.Mediafiles.Find(m.Id);
                    if (mediafile != null)
                        UpdateMediafile(mediafile, m, sourceDate, report);
                }
                else
                {
                    //check if it's been uploaded another way (ie. itf and now we're itfs or vice versa)
                    //scoped to the plan: project copy reuses OfflineId (source row id) in each copied plan
                    mediafile = dbContext.Mediafiles.FirstOrDefault(x => x.PlanId == m.PlanId && x.OfflineId == m.OfflineId && !x.Archived);
                    if (mediafile == null)
                    {
                        if (!Convert.ToBoolean(m.VersionNumber))
                            m.VersionNumber = 1;

                        /* check the artifacttype */
                        if (m.PassageId != null && m.IsVernacular)
                        {
                            if (
                                passageVersions.TryGetValue(
                                    (int)m.PassageId,
                                    out int existingVersion
                                )
                            )
                            {
                                m.VersionNumber = existingVersion + 1;
                            }
                            else
                            {
                                mediafile = dbContext.Mediafiles
                                    .Where(p =>
                                            p.PassageId == m.PassageId
                                            && !p.Archived
                                            && p.ArtifactTypeId == null //IsVernacular
                                    )
                                    .OrderByDescending(p => p.VersionNumber)
                                    .FirstOrDefault();
                                if (mediafile != null)
                                    m.VersionNumber = mediafile.VersionNumber + 1;
                            }
                            passageVersions[(int)m.PassageId] = m.VersionNumber ?? 1;
                        }
                        string originalS3 = m.S3File??"";

                        m.S3File = await mediaService.GetNewFileNameAsync(m);
                        await CopyMediaFile(originalS3, m, archive);

                        _ = dbContext.Mediafiles.Add(
                            new Mediafile
                            {
                                ArtifactTypeId = CheckValidId(m.ArtifactTypeId),
                                ArtifactCategoryId = ValidArtifactCategory(m.ArtifactCategoryId),
                                AudioUrl = m.AudioUrl,
                                ContentType = m.ContentType,
                                Duration = m.Duration,
                                Filesize = m.Filesize,
                                OriginalFile = m.OriginalFile,
                                Languagebcp47 = m.Languagebcp47,
                                //LastModifiedByUserId = m.LastModifiedByUserId,
                                Link = m.Link != null ? m.Link : false,
                                OfflineId = m.OfflineId,
                                PassageId = CheckValidId(m.PassageId),
                                PerformedBy = m.PerformedBy,
                                PlanId = m.PlanId,
                                Position = m.Position,
                                ReadyToShare = m.ReadyToShare,
                                // RecordedbyuserId = m.RecordedbyuserId,
                                RecordedbyUser = m.RecordedbyUser,
                                ResourcePassageId = CheckValidId(m.ResourcePassageId),
                                S3File = m.S3File,
                                Segments = m.Segments,
                                Topic = m.Topic,
                                Transcription = m.Transcription,
                                Transcriptionstate = m.Transcriptionstate,
                                VersionNumber = m.VersionNumber,
                                SourceMediaId = m.SourceMediaId,
                                OfflineSourceMediaId = m.OfflineSourceMediaId ?? m.SourceMediaOfflineId,
                                SourceSegments = m.SourceSegments,
                                LastModifiedBy = m.LastModifiedBy,
                                LastModifiedByUser = m.LastModifiedByUser,
                                DateCreated = m.DateCreated,
                                DateUpdated = DateTime.UtcNow,
                            }
                        );
                        await dbContext.SaveChangesNoTimestampAsync();
                    }
                    else
                        UpdateMediafile(mediafile, m, sourceDate, report);
                }
            }
            return -1;
        }
        private int UpdateGroupMemberships(IList<ResourceObject> lst, int startId, DateTime sourceDate, List<string> report, DateTime dtBail)
        {
            for (int lastIndex = startId; lastIndex < lst.Count; lastIndex++)
            {
                if (DateTime.Now > dtBail && lastIndex > startId)
                    return lastIndex;
                ResourceObject ro = lst[lastIndex];

                Groupmembership gm = ResourceObjectToResource(ro,new Groupmembership());
                Groupmembership? grpmem = dbContext.Groupmemberships.Find(gm.Id);
                if (
                    grpmem != null
                    && !grpmem.Archived
                    && grpmem.FontSize != gm.FontSize
                )
                {
                    if (grpmem.DateUpdated > sourceDate)
                        report.Add(GrpMemChangesReport(grpmem, gm));
                    grpmem.FontSize = gm.FontSize;
                    grpmem.LastModifiedBy = gm.LastModifiedBy;
                    grpmem.LastModifiedByUser = gm.LastModifiedByUser;
                    grpmem.DateUpdated = DateTime.UtcNow;
                    _ = dbContext.Groupmemberships.Update(grpmem);
                }
            }
            return -1;
        }
        private int CreatePassageStateChanges(IList<ResourceObject> lst, int startId, DateTime dtBail)
        {
            for (int lastIndex = startId; lastIndex < lst.Count; lastIndex++)
            {
                if (DateTime.Now > dtBail && lastIndex > startId)
                    return lastIndex;
                ResourceObject ro = lst[lastIndex];

                Passagestatechange psc = ResourceObjectToResource(ro, new Passagestatechange());
                //see if it's already there...
                IQueryable<Passagestatechange> dups =
                        dbContext.Passagestatechanges.Where(c =>
                            c.PassageId == psc.PassageId
                            && c.DateCreated == psc.DateCreated
                            && c.State == psc.State);
                if (!dups.Any())
                { /* if I send psc in directly, the id goes wonky...must be *something* different in the way it is initialized (tried setting id=0), so copy relevant info here */
                    _ = dbContext.Passagestatechanges.Add(
                        new Passagestatechange
                        {
                            PassageId = psc.PassageId,
                            State = psc.State,
                            DateCreated = psc.DateCreated,
                            Comments = psc.Comments,
                            LastModifiedBy = psc.LastModifiedBy,
                            LastModifiedByUser = psc.LastModifiedByUser,
                            DateUpdated = DateTime.UtcNow,
                        }
                    );
                }
            }
            return -1;
        }
        private int CreateIPs(IList<ResourceObject> lst, int startId, DateTime dtBail)
        {
            for (int lastIndex = startId; lastIndex < lst.Count; lastIndex++)
            {
                if (DateTime.Now > dtBail && lastIndex > startId)
                    return lastIndex;
                ResourceObject ro = lst[lastIndex];

                Intellectualproperty ip = ResourceObjectToResource(ro, new Intellectualproperty());
                if (ip.Id > 0)
                {
                    Intellectualproperty? existing = dbContext.IntellectualPropertys.Find(ip.Id);
                    if (existing != null)
                        continue; //do nothing no updateIP currently...
                }
                else
                {
                    //check if it's been uploaded another way (ie. itf and now we're itfs or vice versa)
                    Intellectualproperty? existing = dbContext.IntellectualPropertys
                                        .Where(x => x.OfflineId == ip.OfflineId && !x.Archived)
                                        .FirstOrDefault();
                    if (existing == null)
                    {
                        _ = dbContext.IntellectualPropertys.Add(
                            new Intellectualproperty
                            {
                                RightsHolder = ip.RightsHolder,
                                Notes = ip.Notes,
                                OfflineMediafileId = ip.OfflineMediafileId,
                                OrganizationId = ip.Organization?.Id ?? 0,
                                OfflineId = ip.OfflineId,
                                ReleaseMediafileId = ip.ReleaseMediafile?.Id,
                                LastModifiedBy = CheckValidId(ip.LastModifiedBy),
                                LastModifiedByUser = ip.LastModifiedByUser,
                                DateCreated = ip.DateCreated,
                                DateUpdated = DateTime.UtcNow,
                            }
                        );
                    }

                }
            }
            return -1;
        }
        private int CreateOrgKeyTermTargets(IList<ResourceObject> lst, int startId, DateTime dtBail)
        {
            for (int lastIndex = startId; lastIndex < lst.Count; lastIndex++)
            {
                if (DateTime.Now > dtBail && lastIndex > startId)
                    return lastIndex;
                ResourceObject ro = lst[lastIndex];
                Orgkeytermtarget tt = ResourceObjectToResource(ro, new Orgkeytermtarget(), "");
                if (tt.Id == 0)
                {
                    //check if it's been uploaded another way (ie. itf and now we're itfs or vice versa)
                    Orgkeytermtarget? ktt = dbContext.Orgkeytermtargets
                                        .Where(x => x.OfflineId == tt.OfflineId && !x.Archived)
                                        .FirstOrDefault();
                    if (ktt == null)
                    {
                        _ = dbContext.Orgkeytermtargets.Add(
                            new Orgkeytermtarget
                            {
                                Organization = tt.Organization,
                                OrganizationId = tt.Organization?.Id ?? 0,
                                Term = tt.Term,
                                Target = tt.Target,
                                TermIndex = tt.TermIndex,
                                OfflineId = tt.OfflineId,
                                OfflineMediafileId = tt.OfflineMediafileId,
                                MediafileId = tt.Mediafile?.Id, //this won't ever happen...
                                LastModifiedBy = tt.LastModifiedBy,
                                LastModifiedByUser = tt.LastModifiedByUser,
                                DateCreated = tt.DateCreated,
                                DateUpdated = DateTime.UtcNow,
                            }
                        );
                        //mediafileid will be updated when mediafiles are processed if 0;
                    }
                }
            }
            return -1;
        }

        private async Task<Fileresponse> ProcessSyncFileAsync(
            ZipArchive archive,
            int projectid,
            string sFile,
            int start,
            DateTime dtBail
        )
        {
            IJsonApiOptions options = new JsonApiOptions();
            List<string> report = [];
            List<string> deleted = [];
            DateTime? getsourceDate = CheckSILTranscriber(archive);
            if (getsourceDate == null)
                return ErrorResponse("SILTranscriber not present", sFile);
            //force it to a not nullable type
            DateTime sourceDate = getsourceDate ?? DateTime.Now;
            if (start == 0)
            {
                try
                {
                    ZipArchiveEntry? checkEntry = archive.GetEntry("SILTranscriberOffline");
                    //var exportTime = new StreamReader(checkEntry.Open()).ReadToEnd();
                }
                catch
                {
                    return ErrorResponse("SILTranscriberOffline not present", sFile);
                }

                //check project if provided
                Project? project;
                try
                {
                    project = GetFileProject(archive);

                    if (project == null)
                        return ErrorResponse("Project data not present", sFile);

                    if (projectid > 0)
                    {
                        if (projectid != project.Id)
                        {
                            return NotCurrentProjectResponse(
                                project.Name,
                                sFile
                            );
                        }
                    }
                    if (project.Archived)
                        return ProjectDeletedResponse(project.Name, sFile);
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.Message);
                    return ErrorResponse(
                        "Invalid ITF File - error finding project -" + ex.Message,
                        sFile
                    );
                }
            }
            try
            {
                int startId = -1;
                start = StartIndex.GetStart(start, ref startId);
                while (start < archive.Entries.Count && DateTime.Now < dtBail)
                {
                    ZipArchiveEntry entry = archive.Entries[start];

                    if (!entry.FullName.StartsWith("data"))
                    {
                        start++;
                        continue;
                    }
                    string name = Path.GetFileNameWithoutExtension(entry.Name[2..]);
                    string? json = new StreamReader(entry.Open()).ReadToEnd();
                    Document? doc = JsonSerializer.Deserialize<Document>(
                        json,
                        options.SerializerReadOptions
                    );
                    IList<ResourceObject>? lst = doc?.Data.ManyValue;
                    if (doc == null || lst == null)
                    {
                        start++;
                        continue;
                    }
                    switch (name)
                    {
                        case Tables.Users:
                            startId = UpdateUsers(lst, startId, sourceDate, report, dtBail);
                            break;

                        case Tables.Sections:
                            startId = UpdateSections(lst, startId, sourceDate, report, dtBail);
                            break;

                        case Tables.Passages:
                            int currentuser = CurrentUser()?.Id ?? 0;
                            startId = UpdatePassages(lst, startId, sourceDate, report, dtBail, currentuser);
                            break;

                        case Tables.Discussions:
                            startId = CreateOrUpdateDiscussions(lst, startId, sourceDate, report, dtBail);
                            break;

                        case Tables.Comments:
                            startId = CreateOrUpdateComments(lst, startId, sourceDate, report, dtBail);
                            break;

                        case Tables.Mediafiles:
                            List<Mediafile> sorted = [];
                            foreach (ResourceObject ro in lst)
                            {
                                sorted.Add(ResourceObjectToResource(ro, new Mediafile()));
                            }
                            sorted.Sort(CompareMediafilesByArtifactTypeVersionDate);
                            startId = await CreateOrUpdateMediafiles(sorted, startId, sourceDate, report, dtBail, archive);
                            break;

                        case Tables.GroupMemberships:
                            startId = UpdateGroupMemberships(lst, startId, sourceDate, report, dtBail);
                            break;

                        /*  Local changes to project integrations should just stay local
                        case "projectintegrations":
                            List<ProjectIntegration> pis = jsonApiDeSerializer.DeserializeList<ProjectIntegration>(data);
                            break;
                        */

                        case Tables.PassageStateChanges:
                            startId = CreatePassageStateChanges(lst, startId, dtBail);
                            break;

                        case Tables.IntellectualPropertys:
                            startId = CreateIPs(lst, startId, dtBail);
                            break;

                        case Tables.OrgKeyTermTargets:
                            startId = CreateOrgKeyTermTargets(lst, startId, dtBail);
                            break;

                        default:
                            startId = -1;
                            break;

                    }
                    start = StartIndex.SetStart(start, ref startId);
                }
                int ret = await dbContext.SaveChangesNoTimestampAsync();
                bool complete = false;
                if (start == archive.Entries.Count)
                {
                    int planId = SyncFilePlanId(archive);
                    if (planId <= 0) //don't return incomplete - the client would keep resuming
                        Logger.LogWarning("Sync import {File}: no plan for the file's project, offline links not resolved", sFile);
                    complete = UpdateOfflineIds(dtBail, planId);
                }

                _ = report.RemoveAll(s => s.Length == 0);

                return new Fileresponse()
                {
                    Message = "[" + string.Join(",", report) + "]",
                    FileURL = sFile,
                    Status = complete ? HttpStatusCode.OK : HttpStatusCode.PartialContent,
                    ContentType = "application/itf",
                    Startindex = complete ? "-1" : start.ToString(),
                };
            }
            catch (Exception ex)
            {
                return ErrorResponse(
                    ex.Message
                        + (
                            ex.InnerException != null && ex.InnerException.Message != ""
                                ? "=>" + ex.InnerException.Message
                                : ""
                        ),
                    sFile
                );
            }
        }
        private static DateTime? CheckSILTranscriber(ZipArchive archive)
        {
            try
            {
                ZipArchiveEntry? sourceEntry = archive.GetEntry("SILTranscriber");
                return sourceEntry == null ? null : Convert.ToDateTime(new StreamReader(sourceEntry.Open()).ReadToEnd());
            }
            catch
            {
                return null;
            }
        }
        private async Task<Organization> CreateNewOrg(Organization sourceOrg, bool sameName, bool addLang, User user)
        {
            int tryn = 1;
            string lang = "";
            if (addLang && sourceOrg.DefaultParams != null)
            {
                try
                {
                    JObject? x = JObject.Parse(sourceOrg.DefaultParams);
                    JToken? lpToken = x?["langProps"];
                    if (lpToken is JObject lp)
                    {
                        lang = lp["languageName"]?.ToString() ?? "";
                        if (!string.IsNullOrEmpty(lang))
                            lang = " " + lang;
                    }
                }
                catch
                {
                    // If JSON parsing fails or structure is unexpected, just use empty lang
                }
            }
            string sourceName = (sourceOrg.Name??"team").Replace(">", "").Replace("<", "");
            string orgname = sourceName+lang+(sameName ? "" : "_c"+tryn++).ToString();
            while (dbContext.Organizations.FirstOrDefault(x => x.Name == orgname && !x.Archived) != null)
            {
                orgname = sourceName + lang + "_c" + tryn++.ToString();
            }
            EntityEntry<Organization>? t = dbContext.Organizations.Add(
                new Organization
                {
                    Name = orgname,
                    PublicByDefault = true,
                    Description = sourceOrg.Description,
                    DefaultParams = sourceOrg.DefaultParams,
                    OwnerId = user.Id,
                });
            dbContext.SaveChanges();
            //get it again because the slug should be there...
            await dbContext.Entry(t.Entity).ReloadAsync();

            dbContext.Organizationmemberships.Add(
                new Organizationmembership
                {
                    OrganizationId = t.Entity.Id,
                    UserId = user.Id,
                    RoleId = dbContext.Roles.First(r => r.Rolename == RoleName.Admin && r.Orgrole).Id,
                });
            EntityEntry<Group>? g = dbContext.Groups.Add(new Group
            {
                Name = "All users of " + orgname,
                Abbreviation= "all-users",
                OwnerId= t.Entity.Id,
                AllUsers = true,
            });
            dbContext.SaveChanges();
            dbContext.Groupmemberships.Add(
                new Groupmembership
                {
                    GroupId = g.Entity.Id,
                    UserId = user.Id,
                    RoleId = dbContext.Roles.First(r => r.Rolename == RoleName.Admin && r.Grouprole).Id,
                });
            try
            {
                dbContext.SaveChanges();
            }
            catch (Exception e)
            {
                Console.WriteLine(e.Message);
            }

            return t.Entity;
        }
        private Project CreateNewProject(Project source, bool sameName, int orgId, User user)
        {
            dbContext.SaveChanges();
            int tryn = 1;
            string projname = source.Name+(sameName ? "" : "_c"+tryn++).ToString();
            while (dbContext.Projects.FirstOrDefault(x => x.OrganizationId == orgId && x.Name == projname && !x.Archived) != null)
            {
                projname = source.Name + "_c" + tryn++.ToString();
            }
            Group allusers = dbContext.Groups.First(g => g.OwnerId == orgId && g.AllUsers && !g.Archived);
            EntityEntry<Project>? t = dbContext.Projects.Add(
                new Project
                {
                    Name = projname,
                    ProjecttypeId = source.ProjecttypeId,
                    Description = source.Description,
                    DefaultParams = source.DefaultParams,
                    OwnerId = user.Id,
                    OrganizationId= orgId,
                    Language= source.Language,
                    LanguageName= source.LanguageName,
                    IsPublic = false, //if they have permission, they can turn it on themselves
                    Uilanguagebcp47 = source.Uilanguagebcp47,
                    DefaultFont = source.DefaultFont,
                    DefaultFontSize = source.DefaultFontSize,
                    Rtl = source.Rtl,
                    GroupId = allusers.Id,
                    SpellCheck = source.SpellCheck,
                    AllowClaim = source.AllowClaim,
                    // Publishing/Editing permissions
                    EditsheetGroupId = null,
                    EditsheetUserId = null,
                    PublishGroupId = null,
                    PublishUserId = null,
                    // Slug and DateArchived will be handled automatically or should be null for new projects
                });
            dbContext.SaveChanges();

            return t.Entity;
        }
        private async Task<Plan> CreateNewPlan(Plan source, Project project, User user)
        {
            EntityEntry<Plan>? t = dbContext.Plans.Add(
                new Plan
                {
                    Name = project.Name, //use the new project name which might have been modified so as not to duplicate source project name if in same org
                    PlantypeId = source.PlantypeId,
                    ProjectId = project.Id,
                    OwnerId = user.Id,
                    OrganizedBy = source.OrganizedBy,
                    Tags = source.Tags,
                    Flat = source.Flat,
                    SectionCount = source.SectionCount,
                });
            dbContext.SaveChanges();
            await dbContext.Entry(t.Entity).ReloadAsync();
            return t.Entity;
        }
        #region Copy
        private IdMap CopySections(List<Section> lst, int planid, DateTime? dtBail)
        {
            IdMap result = [];
            Dictionary<string, Section> map = [];
            for (int ix = 0; ix < lst.Count; ix++)
            {
                Section s = lst[ix];
                string id = s.OfflineId ?? "error";
                if (!map.ContainsKey(id) && s.PlanId == planid)  //supporting sections will not be imported
                {
                    s.Published = false;
                    s.PublishTo = "{}";
                    s.DateUpdated = DateTime.UtcNow;
                    EntityEntry<Section>? t = dbContext.Sections.Add(s);
                    map.Add(id, t.Entity);
                }
                else
                    result.TryAdd(id, -1);
                if (dtBail != null && DateTime.Now > dtBail)
                    break;
            }
            dbContext.SaveChanges();

            foreach (KeyValuePair<string, Section> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }
        private IdMap CopyPassages(List<Passage> lst, string mapKey, DateTime? dtBail)
        {
            IdMap result = [];
            Dictionary<string, Passage> map = [];
            for (int ix = 0; ix < lst.Count && (dtBail == null || DateTime.Now < dtBail); ix++)
            {
                Passage p = lst[ix];
                string id = p.OfflineId ?? "error";
                if (!map.ContainsKey(id))
                {
                    p.StepComplete = MapStepComplete(p.StepComplete, mapKey);
                    p.DateUpdated = DateTime.UtcNow;
                    EntityEntry<Passage>? t = dbContext.Passages.Add(p);
                    map.Add(id, t.Entity);
                }
                else
                    result.TryAdd(id, -1);
            }
            dbContext.SaveChanges();

            foreach (KeyValuePair<string, Passage> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }
        private IdMap MapUsers(List<User> lst)
        {
            IdMap map = [];
            int currentuser = CurrentUser()?.Id ?? 0;
            foreach (User u in lst)
            {
                User? myu = null;
                if (!string.IsNullOrEmpty(u.Email))
                    myu = dbContext.Users.FirstOrDefault(m => m.Email == u.Email && !m.Archived);
                map.TryAdd(u.OfflineId ?? "error", myu?.Id ?? currentuser);
            }
            return map;
        }
#pragma warning disable CA1862 // Use the 'StringComparison' method overloads to perform case-insensitive string comparisons
        private IdMap MapActivityStates(List<Activitystate> lst)
        {
            IdMap map = [];
            int done = dbContext.Activitystates.FirstOrDefault(m => m.State == "done")?.Id??0;
            foreach (Activitystate r in lst)
            {
                Activitystate? myr = dbContext.Activitystates.FirstOrDefault(m => m.State.ToLower() == r.State.ToLower());
                map.TryAdd(r.OfflineId ?? "error", myr?.Id ?? done);
            }
            return map;
        }
        private IdMap MapPassageTypes(List<Passagetype> lst)
        {
            IdMap map = [];
            foreach (Passagetype r in lst)
            {
                Passagetype? myr = dbContext.Passagetypes.FirstOrDefault(m => m.Abbrev == r.Abbrev.ToUpper());
                if (myr != null)
                    map.TryAdd(r.OfflineId ?? "error", myr.Id);
            }
            return map;
        }
        private IdMap MapPlanTypes(List<Plantype> lst)
        {
            IdMap map = [];
            int other = dbContext.Plantypes.FirstOrDefault(m => m.Name == "Other")?.Id??0;

            foreach (Plantype r in lst)
            {
                Plantype? myr = dbContext.Plantypes.FirstOrDefault(m => m.Name.ToLower() == r.Name.ToLower());
                map.TryAdd(r.OfflineId ?? "error", myr?.Id ?? other);
            }
            return map;
        }
        private IdMap MapProjectTypes(List<Projecttype> lst)
        {
            IdMap map = [];
            int other = dbContext.Projecttypes.FirstOrDefault(m => m.Name == "Generic")?.Id??0;

            foreach (Projecttype r in lst)
            {
                Projecttype? myr = dbContext.Projecttypes.FirstOrDefault(m => m.Name.ToLower() == r.Name.ToLower());
                map.TryAdd(r.OfflineId ?? "error", myr?.Id ?? other);
            }
            return map;
        }
        private IdMap MapRoles(List<Role> lst)
        {
            IdMap map = [];
            int def = dbContext.Roles.First(r => r.Rolename == RoleName.Admin && r.Orgrole).Id;

            foreach (Role r in lst)
            {
                Role? myr = dbContext.Roles.FirstOrDefault(m => m.Rolename == r.Rolename);
                map.TryAdd(r.OfflineId ?? "error", myr?.Id ?? def);
            }
            return map;
        }
        private IdMap MapWorkflowsteps(List<Workflowstep> lst)
        {
            IdMap map = [];
            int def = dbContext.Workflowsteps.FirstOrDefault(m => m.Name == "Done" && m.Process == "OBT"  && !m.Archived)?.Id ?? 0;

            foreach (Workflowstep r in lst)
            {
                Workflowstep? myr = dbContext.Workflowsteps.FirstOrDefault(m => m.Name.ToLower() == r.Name.ToLower() && m.Process.ToLower() == r.Process.ToLower() && !m.Archived);
                map.TryAdd(r.OfflineId ?? "error", myr?.Id ?? def);
            }
            return map;
        }
        private IdMap MapIntegrations(List<Integration> lst)
        {
            IdMap map = [];
            foreach (Integration r in lst)
            {
                Integration? myr = dbContext.Integrations.FirstOrDefault(m => m.Name.ToLower() == r.Name.ToLower() && !m.Archived);
                if (myr != null)
                    map.TryAdd(r.OfflineId ?? "error", myr.Id);
            }
            return map;
        }
        private IdMap CopyArtifactCategorys(List<Artifactcategory> lst, int orgId)
        {
            Dictionary<string, Artifactcategory> map = [];
            foreach (Artifactcategory c in lst)
            {
                string id = c.OfflineId ?? "error";
                if (id == "error" || map.ContainsKey(id))
                    continue;

                Artifactcategory? myc = ResolveArtifactCategory(c, orgId, map.Values, false);
                if (myc == null)
                {
                    c.DateUpdated = DateTime.UtcNow;
                    EntityEntry<Artifactcategory>? t = dbContext.Artifactcategorys.Add(c);
                    map.Add(id, t.Entity);
                }
                else
                {
                    map.Add(id, myc);
                }
            }
            dbContext.SaveChanges();
            IdMap result = [];
            foreach (KeyValuePair<string, Artifactcategory> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }
        private Artifactcategory? ResolveArtifactCategory(Artifactcategory category, int orgId, IEnumerable<Artifactcategory>? pendingCategories = null, bool createIfMissing = false)
        {
            string categoryName = category.Categoryname ?? string.Empty;
            //category_unique_name includes archived rows, so revive an archived match rather than inserting a duplicate
            Artifactcategory? existing = dbContext.Artifactcategorys.FirstOrDefault(m => m.Id == category.Id && !m.Archived);
            existing ??= dbContext.Artifactcategorys.FirstOrDefault(m => m.OrganizationId == orgId && m.Categoryname == categoryName
                            && m.Discussion == category.Discussion && m.Resource == category.Resource && m.Note == category.Note);

            existing ??= dbContext.Artifactcategorys.FirstOrDefault(m => m.OrganizationId == null && m.Categoryname == categoryName);
            if (existing?.Archived ?? false)
            {
                existing.Archived = false;
                existing.DateUpdated = DateTime.UtcNow;
                dbContext.Artifactcategorys.Update(existing);
                dbContext.SaveChanges();
            }
            existing ??= pendingCategories?.FirstOrDefault(value => value.Categoryname == categoryName
                            && value.Discussion == category.Discussion && value.Resource == category.Resource && value.Note == category.Note);

            if (existing != null || !createIfMissing)
                return existing;

            category.Id = 0;
            category.OrganizationId = orgId;
            category.DateUpdated = DateTime.UtcNow;
            EntityEntry<Artifactcategory>? created = dbContext.Artifactcategorys.Add(category);
            dbContext.SaveChanges();
            return created.Entity;
        }
        private IdMap MapArtifactTypes(IList<ResourceObject> lst, string mapKey)
        {
            IdMap map = [];
            foreach (ResourceObject ro in lst)
            {
                Artifacttype a = ResourceObjectToResource(ro, new Artifacttype(), mapKey);

                Artifacttype? myc = dbContext.Artifacttypes.FirstOrDefault(m => m.OrganizationId == null && m.Typename == a.Typename && !m.Archived) ?? throw new Exception("missing type" + a.Typename);

                map.Add(a.OfflineId ?? "", myc.Id);
            }
            return map;
        }
        private IdMap CopyOrgSchemes(IList<Organizationscheme> lst, int orgId)
        {
            Dictionary<string, Organizationscheme> map = [];
            foreach (Organizationscheme s in lst)
            {
                string id = s.OfflineId ?? "error";
                Organizationscheme? ex = dbContext.Organizationschemes.Where(o => o.OrganizationId == orgId && o.Name == s.Name && !o.Archived).FirstOrDefault();
                if (ex != null)
                    map.Add(id, ex);
                else
                {
                    if (!map.ContainsKey(id))
                    {
                        s.DateUpdated = DateTime.UtcNow;
                        EntityEntry<Organizationscheme>? t = dbContext.Organizationschemes.Add(s);
                        map.Add(id, t.Entity);
                    }
                }
            }
            dbContext.SaveChanges();
            IdMap result = [];
            foreach (KeyValuePair<string, Organizationscheme> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }
        private IdMap CopyOrgSchemeSteps(IList<Organizationschemestep> lst)
        {
            Dictionary<string, Organizationschemestep> map = [];
            foreach (Organizationschemestep s in lst)
            {
                string id = s.OfflineId ?? "error";
                Organizationschemestep? ex = dbContext.Organizationschemesteps.Where(o => o.OrganizationschemeId == s.OrganizationschemeId && o.OrgWorkflowStepId == s.OrgWorkflowStepId && !o.Archived).FirstOrDefault();
                if (ex != null)
                    map.Add(id, ex);
                else
                {
                    if (!map.ContainsKey(id))
                    {
                        EntityEntry<Organizationschemestep>? t = dbContext.Organizationschemesteps.Add(
                            new Organizationschemestep
                            {
                                OrganizationschemeId = s.OrganizationschemeId,
                                OrgWorkflowStepId = s.OrgWorkflowStepId,
                                UserId = s.UserId,
                                GroupId = s.GroupId,
                            });
                        map.Add(id, t.Entity);
                    }
                }
            }
            dbContext.SaveChanges();
            IdMap result = [];
            foreach (KeyValuePair<string, Organizationschemestep> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }

        private IdMap CopyOrgKeyTerms(IList<Orgkeyterm> lst, int orgId)
        {
            Dictionary<string, Orgkeyterm> map = [];
            foreach (Orgkeyterm s in lst)
            {
                string id = s.OfflineId ?? "error";
                Orgkeyterm? ex = dbContext.Orgkeyterms.Where(o => o.OrganizationId == orgId && o.Term == s.Term && !o.Archived).FirstOrDefault();
                if (ex != null)
                    map.Add(id, ex);
                else
                {
                    if (!map.ContainsKey(id))
                    {
                        s.DateUpdated = DateTime.UtcNow;
                        EntityEntry<Orgkeyterm>? t = dbContext.Orgkeyterms.Add(s);
                        map.Add(id, t.Entity);
                    }
                }
            }
            dbContext.SaveChanges();
            IdMap result = [];
            foreach (KeyValuePair<string, Orgkeyterm> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }
        private static bool AreToolsEquivalent(string? tool1, string? tool2)
        {
            if (string.IsNullOrEmpty(tool1) && string.IsNullOrEmpty(tool2))
                return true;
            if (string.IsNullOrEmpty(tool1) || string.IsNullOrEmpty(tool2))
                return false;

            try
            {
                JObject json1 = JObject.Parse(tool1);
                JObject json2 = JObject.Parse(tool2);

                string? toolValue1 = json1["tool"]?.ToString();
                string? toolValue2 = json2["tool"]?.ToString();

                // Tool values must match
                if (toolValue1 != toolValue2)
                    return false;

                // If either has settings, compare them
                string? settings1 = json1["settings"]?.ToString();
                string? settings2 = json2["settings"]?.ToString();

                // If both have non-empty settings, they must match
                bool hasSettings1 = !string.IsNullOrEmpty(settings1);
                bool hasSettings2 = !string.IsNullOrEmpty(settings2);

                return (!hasSettings1 && !hasSettings2) || settings1 == settings2;
            }
            catch
            {
                return tool1 == tool2;
            }
        }

        private IdMap CopyOrgworkflowsteps(IList<Orgworkflowstep> lst, int orgId)
        {
            Dictionary<string, Orgworkflowstep> map = [];
            List<Orgworkflowstep> destSteps = [.. dbContext.Orgworkflowsteps.Where(o => o.OrganizationId == orgId && !o.Archived).OrderBy(o => o.Sequencenum)];
            foreach (Orgworkflowstep s in lst.OrderBy(o => o.Sequencenum))
            {
                string id =  s.OfflineId ?? "error";
                Orgworkflowstep? ex = null;
                List<Orgworkflowstep> steps = destSteps.FindAll(o => AreToolsEquivalent(o.Tool, s.Tool));
                //if there are more than one, try to match by name too
                if (steps.Count > 0)
                {
                    ex = steps.FirstOrDefault(o => o.Name == s.Name);
                    //if there isn't a name match, find the first one we haven't used
                    ex ??= steps.FirstOrDefault(o => !map.ContainsValue(o)) ?? steps.Last();
                }
                if (ex != null && !map.ContainsValue(ex))
                    map.Add(id, ex);
                else
                {
                    if (!map.ContainsKey(id))
                    {
                        string uniqueName = s.Name;
                        int tryn = 1;
                        while (destSteps.Any(o => o.Process == s.Process && o.Name == uniqueName))
                            uniqueName = s.Name + "_c" + tryn++;
                        s.Name = uniqueName;

                        s.DateUpdated = DateTime.UtcNow;
                        EntityEntry<Orgworkflowstep>? t = dbContext.Orgworkflowsteps.Add(s);
                        destSteps.Add(t.Entity);
                        map.Add(id, t.Entity);
                    }
                }
            }
            dbContext.SaveChanges();
            IdMap result = [];
            foreach (KeyValuePair<string, Orgworkflowstep> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }
        private IdMap FindOrgworkflowsteps(IList<Orgworkflowstep> lst, int orgId)
        {
            Dictionary<string, Orgworkflowstep> map = [];
            foreach (Orgworkflowstep s in lst)
            {
                string id = s.OfflineId ?? "error";
                Orgworkflowstep? ex = dbContext.Orgworkflowsteps.Where(o => o.OrganizationId == orgId && o.Name == s.Name && !o.Archived).FirstOrDefault();
                if (ex != null)
                    map.Add(id, ex);
                else
                {
                    if (!map.ContainsKey(id))
                    {
                        EntityEntry<Orgworkflowstep>? t = dbContext.Orgworkflowsteps.Add(
                        new Orgworkflowstep
                        {
                            OrganizationId= orgId,
                            Process = s.Process,
                            Name = s.Name,
                            Sequencenum= s.Sequencenum,
                            Tool = s.Tool,
                            Permissions = s.Permissions,  //will this need to be adapted???  TODO
                        });
                        map.Add(id, t.Entity);
                    }
                }
            }
            dbContext.SaveChanges();
            IdMap result = [];
            foreach (KeyValuePair<string, Orgworkflowstep> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;

        }
        private IdMap CopyOrgkeytermtargets(IList<Orgkeytermtarget> lst)
        {
            Dictionary<string, Orgkeytermtarget> map = [];
            foreach (Orgkeytermtarget s in lst)
            {
                string id = s.OfflineId ?? "error";
                if (!map.ContainsKey(id))
                {
                    s.DateUpdated = DateTime.UtcNow;
                    EntityEntry<Orgkeytermtarget>? t = dbContext.Orgkeytermtargets.Add(s);
                    map.Add(id, t.Entity);
                }
            }
            dbContext.SaveChanges();
            IdMap result = [];
            foreach (KeyValuePair<string, Orgkeytermtarget> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }
        private void CopyOrgkeytermreferences(IList<Orgkeytermreference> lst)
        {
            foreach (Orgkeytermreference s in lst)
            {
                string id = s.OfflineId ?? "error";
                s.DateUpdated = DateTime.UtcNow;
                EntityEntry<Orgkeytermreference>? t = dbContext.Orgkeytermreferences.Add(s);
            }
            dbContext.SaveChanges();
            return;
        }
        private IdMap CopyGraphics(List<Graphic> lst, string mapKey, IdMap oldmap, DateTime? dtBail = null)
        {
            for (int ix = 0; ix < lst.Count && (dtBail == null || DateTime.Now < dtBail); ix++)
            {
                Graphic g = lst[ix];
                string id = g.OfflineId ?? "error";
                if (!oldmap.ContainsKey(id))
                {
                    int? newResourceId = g.ResourceType switch
                    {
                        "passage" => GetMappedId(Tables.Passages, mapKey, g.ResourceId.ToString()) ?? g.ResourceId,
                        "category" => GetMappedId(Tables.ArtifactCategorys, mapKey, g.ResourceId.ToString()) ?? g.ResourceId,
                        "section" => GetMappedId(Tables.Sections, mapKey, g.ResourceId.ToString()) ?? g.ResourceId,
                        _ => throw new Exception($"Unknown graphic resource type '{g.ResourceType}' must be passage, section, or category")
                    };
                    int savedId = 0;
                    if (newResourceId != null && newResourceId != g.ResourceId)
                    {
                        g.ResourceId = (int)newResourceId;
                        if (!dbContext.Graphics.Where(og => og.OrganizationId == g.OrganizationId && og.ResourceType == g.ResourceType && og.ResourceId == g.ResourceId).Any())
                        {
                            g.DateUpdated = DateTime.UtcNow;
                            EntityEntry<Graphic>? t = dbContext.Graphics.Add(g);
                            dbContext.SaveChanges();
                            savedId = t.Entity.Id;
                        }
                    }
                    if (savedId == 0)
                    {
                        Graphic? e = dbContext.Graphics.Where(og => og.OrganizationId == g.OrganizationId && og.ResourceType == g.ResourceType && og.ResourceId == g.ResourceId).FirstOrDefault();
                        savedId = e?.Id ?? 0;
                    }
                    SaveId(Tables.Graphics, id, savedId, mapKey);
                    _ = oldmap.TryAdd(id, savedId);
                }
            }
            return oldmap;
        }

        private void CopyIP(List<Intellectualproperty> lst)
        {
            foreach (Intellectualproperty ip in lst)
            {
                ip.DateUpdated = DateTime.UtcNow;
                _ = dbContext.IntellectualPropertys.Add(ip);
            }
        }
        private IdMap CopySectionResources(List<Sectionresource> lst, int orgId, int projectId, DateTime? dtBail)
        {
            Dictionary<string, Sectionresource> map = [];
            int internalize= dbContext.Orgworkflowsteps.Where(s => s.OrganizationId == orgId && !s.Archived).ToList().Where(s => s.Tool.Contains("{\"tool\": \"resource")).FirstOrDefault()?.Id ?? 0;
            for (int ix = 0; ix < lst.Count && (dtBail == null || DateTime.Now < dtBail); ix++)
            {
                Sectionresource sr = lst[ix];
                int stepId = sr.OrgWorkflowStepId;
                if (stepId == 0)
                    stepId = internalize;
                int? m = sr.MediafileId;
                if (sr.MediafileId != null && (m ?? 0) == 0)
                {
                    Console.WriteLine($"Mediafile {sr.MediafileId} not found");
                    sr.MediafileId = null;
                }
                sr.ProjectId = projectId;
                string id = sr.OfflineId ?? "error";
                if (!map.ContainsKey(id))
                {
                    sr.DateUpdated = DateTime.UtcNow;
                    EntityEntry<Sectionresource>? t =  dbContext.Sectionresources.Add(sr);
                    map.Add(id, t.Entity);
                }
            }
            dbContext.SaveChanges();
            IdMap result = [];
            foreach (KeyValuePair<string, Sectionresource> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }
        private void CopySectionResourceUsers(IList<Sectionresourceuser> lst)
        {
            foreach (Sectionresourceuser sr in lst)
            {
                _ = dbContext.Sectionresourceusers.Add(
                   new Sectionresourceuser
                   {
                       SectionResourceId = sr.SectionResourceId, // sectionResourceMap.GetValueOrDefault(sr.SectionResourceId),
                       UserId = sr.UserId,
                   });
            }
        }
        private IdMap CopyMediareplacements(List<Mediareplacement> lst, DateTime? dtBail)
        {
            Dictionary<string, Mediareplacement> map = [];
            IdMap result = [];
            for (int ix = 0; ix < lst.Count && (dtBail == null || DateTime.Now < dtBail); ix++)
            {
                Mediareplacement mr = lst[ix];
                string id = mr.OfflineId ?? "error";
                if (id == "error")
                    continue;
                if (mr.PassageId <= 0 || mr.ReplacementMediafileId <= 0)
                {
                    result.TryAdd(id, -1);
                    continue;
                }
                if (!map.ContainsKey(id))
                {
                    mr.DateUpdated = DateTime.UtcNow;
                    EntityEntry<Mediareplacement> entry = dbContext.Mediareplacements.Add(mr);
                    map.Add(id, entry.Entity);
                }
            }
            dbContext.SaveChanges();
            foreach (KeyValuePair<string, Mediareplacement> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }
        private IdMap CopySharedResources(List<Sharedresource> lst, IdMap srmap, DateTime? dtBail)
        {
            IdMap.KeyCollection alreadydone = srmap.Keys;
            Dictionary<string, Sharedresource> map = [];
            IdMap result = [];

            for (int ix = 0; ix < lst.Count; ix++)
            {
                Sharedresource sr = lst[ix];
                string id = sr.OfflineId ?? "error";
                if (id == "error")
                    continue;

                if (sr.PassageId != null && !alreadydone.Contains(id) && !map.ContainsKey(id) && !dbContext.Sharedresources.Where(r => r.PassageId == sr.PassageId && r.Note == sr.Note).Any())
                {
                    sr.DateUpdated = DateTime.UtcNow;
                    EntityEntry<Sharedresource>? t = dbContext.Sharedresources.Add(sr);
                    map.Add(id, t.Entity);
                }
                else
                {
                    result.TryAdd(id, -1);
                    Console.WriteLine($"Skipping shared resource with id {id} because it already exists in the map or database");
                }
                if (dtBail != null && DateTime.Now > dtBail)
                    break;
            }
            dbContext.SaveChanges();
            foreach (KeyValuePair<string, Sharedresource> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }
        private void CopySharedResourceReferences(IList<Sharedresourcereference> lst)
        {
            foreach (Sharedresourcereference srr in lst)
            {
                srr.DateUpdated = DateTime.UtcNow;
                _ = dbContext.Sharedresourcereferences.Add(srr);
            }
            dbContext.SaveChanges();
        }
        private string? MapStepComplete(string? source, string? mapKey)
        {
            if (source == null)
                return null;
            if (string.IsNullOrEmpty(mapKey)) //same org
                return source;
            JObject result = JObject.Parse(source ?? "{}");
            JToken? js = result["completed"];
            if (js != null && js.Type == JTokenType.Array)
            {
                foreach (JToken entry in js.Children())
                {
                    if (int.TryParse(entry["stepid"]?.ToString(), out int id))
                        entry["stepid"] = GetMappedId(Tables.OrgWorkflowSteps, mapKey, id.ToString()).ToString();
                }
                return result.ToString();
            }
            return null;
        }
        //media copies run a few at a time; only the S3 work is parallel (dbContext and ZipArchive are not thread safe)
        private const int MediaCopyParallel = 6;
        private const long MediaCopyBatchBytes = 100_000_000;
        //media copy throughput (read from the zip + upload), measured per batch; start with a cautious guess
        private const double AssumedMediaBytesPerSecond = 10_000_000;
        private double mediaBytesPerSecond = AssumedMediaBytesPerSecond;
        private int mediaCopiedThisRequest = 0;
        //api gateway (and the lambda) stop at 29s; a batch must be done (and saved) well before that
        private static readonly TimeSpan MediaHardDeadlineAfterBail = TimeSpan.FromSeconds(8);
        private long EstimateMediaBytes(Mediafile m, ZipArchive? archive)
        {
            if (archive != null)
            {
                string originalS3File = m.S3File ?? "";
                if (originalS3File.Contains("://") || originalS3File.Contains('?'))
                    originalS3File = FileName.S3ObjectName(originalS3File);
                ZipArchiveEntry? entry = FindMediaEntry(archive, originalS3File, string.IsNullOrEmpty(m.OriginalFile) ? m.AudioUrl : m.OriginalFile);
                if (entry != null)
                    return entry.Length;
            }
            return Math.Max(m.Filesize, 0);
        }
        private sealed class PendingMediaCopy(Mediafile m, string id)
        {
            public Mediafile M { get; } = m;
            public string Id { get; } = id;
            public string OriginalS3File { get; set; } = "";
            public bool HasSourceS3File { get; set; }
            public bool CentralCopy { get; set; }
            public bool CopyIt { get; set; }
            public bool Overwrite { get; set; }
            public string TargetDir { get; set; } = "";
            public string SourceDir { get; set; } = "";
            public MemoryStream? Data { get; set; }
        }
        //index the zip's entries by name once instead of scanning all entries for every media file
        private ZipArchive? mediaEntryArchive;
        private Dictionary<string, ZipArchiveEntry> mediaEntryIndex = [];
        private ZipArchiveEntry? FindMediaEntry(ZipArchive archive, string originalS3File, string? originalFile)
        {
            if (!ReferenceEquals(mediaEntryArchive, archive))
            {
                mediaEntryIndex = [];
                foreach (ZipArchiveEntry e in archive.Entries)
                    mediaEntryIndex.TryAdd(e.Name, e);
                mediaEntryArchive = archive;
            }
            return mediaEntryIndex.GetValueOrDefault(originalS3File)
                ?? (originalFile != null ? mediaEntryIndex.GetValueOrDefault(originalFile) : null);
        }
        //Destination keys handed out in this request, per directory. GetFilename only checks S3, and a batch's copies
        //run in parallel, so two recordings with the same original filename could both see the same absent key and
        //overwrite each other's audio. Reserving here makes every non-overwrite destination in the request distinct;
        //keys from earlier requests are already in S3, where GetFilename finds them.
        private readonly Dictionary<string, HashSet<string>> reservedS3Keys = [];
        private async Task<string> ReserveS3FilenameAsync(string dir, string originalFile, bool overwrite, string suffix)
        {
            string name = await _S3Service.GetFilename(dir, originalFile, overwrite, suffix);
            if (overwrite)
                return name; //shared folders (S3Folder / source media) are meant to reuse the key
            lock (reservedS3Keys)
            {
                if (!reservedS3Keys.TryGetValue(dir, out HashSet<string>? names))
                    reservedS3Keys[dir] = names = new(StringComparer.Ordinal);
                while (!names.Add(name))
                    name = $"{Path.GetFileNameWithoutExtension(name)}__{Guid.NewGuid()}{Path.GetExtension(name)}";
                return name;
            }
        }
        private async Task CopyMediaToS3Async(PendingMediaCopy p, string suffix, bool fromArchive)
        {
            Mediafile m = p.M;
            try
            {
                if (fromArchive)
                {
                    if (p.CentralCopy && p.HasSourceS3File)
                        p.CopyIt = !await _S3Service.FileExistsAsync(m.S3File ?? "junk", p.TargetDir);
                    if (p.CopyIt)
                    {
                        m.S3File = await ReserveS3FilenameAsync(p.TargetDir, m.OriginalFile ?? "", p.Overwrite, suffix);
                        if (p.Data != null)
                        {
                            p.Data.Position = 0;
                            _ = await _S3Service.UploadFileAsync(p.Data, true, m.S3File ?? "", p.TargetDir);
                            m.AudioUrl = _S3Service.SignedUrlForGet(m.S3File ?? "", p.TargetDir, m.ContentType ?? "").Message;
                        }
                    }
                }
                else if (p.CopyIt)
                {
                    m.S3File = await ReserveS3FilenameAsync(p.TargetDir, m.OriginalFile ?? "", p.Overwrite, suffix);
                    S3Response response = await _S3Service.CopyFile(p.OriginalS3File, m.S3File, p.SourceDir, p.TargetDir);
                    if (response.Status == HttpStatusCode.OK)
                        m.AudioUrl = _S3Service.SignedUrlForGet(m.S3File ?? "", p.TargetDir, m.ContentType ?? "").Message;
                }
            }
            catch (Exception ex)
            {
                // one bad S3 object must not abort the whole copy; row is still saved so resume can skip it
                Logger.LogError(ex, "Copy mediafile {id} {file}", p.Id, p.OriginalS3File);
            }
            finally
            {
                p.Data?.Dispose();
                p.Data = null;
            }
        }
        private async Task<IdMap> CopyMediafilesAsync(List<Mediafile> lst, Plan plan,
            string mapKey, DateTime? dtBail, ZipArchive? archive)
        {
            //the lst has already skipped the ones in oldmap
            //the planid in the lst is still the old one
            IdMap oldmap = GetMediafileMap(mapKey);
            string suffix = "_" + plan.Slug;
            Dictionary<int, string> dirByPlan = [];
            Dictionary<int, string> sourceDirByPlan = [];
            int ix = 0;
            DateTime? hardDeadline = dtBail?.Add(MediaHardDeadlineAfterBail);
            //and never past the lambda's own end (less time to save and respond)
            DateTime lambdaEnd = BailTime(60, 5);
            if (hardDeadline > lambdaEnd)
                hardDeadline = lambdaEnd;
            bool outOfTime = false;
            //start batches until dtBail; size each one so it should finish (at the measured rate) before hardDeadline
            while (ix < lst.Count && !outOfTime && (dtBail == null || DateTime.Now < dtBail))
            {
                DateTime batchStart = DateTime.Now;
                List<PendingMediaCopy> batch = [];
                long batchBytes = 0;
                //1. sequential: everything that uses dbContext or reads the zip
                while (ix < lst.Count && batch.Count < MediaCopyParallel && batchBytes < MediaCopyBatchBytes)
                {
                    string id = lst[ix].OfflineId ?? "error";
                    if (oldmap.ContainsKey(id) || batch.Any(b => b.Id == id))
                    {
                        ix++;
                        continue;
                    }
                    //always copy at least one file per request so the import moves forward, otherwise stay inside the time budget
                    if (hardDeadline != null && (batch.Count > 0 || mediaCopiedThisRequest > 0))
                    {
                        double seconds = (batchBytes + EstimateMediaBytes(lst[ix], archive)) / mediaBytesPerSecond;
                        if (DateTime.Now.AddSeconds(seconds) > hardDeadline)
                        {
                            outOfTime = true;
                            break;
                        }
                    }
                    Mediafile m = lst[ix++];
                    PendingMediaCopy p = new(m, id);
                    if (m.SourceMedia == null && m.SourceMediaId != null)
                    {
                        m.OfflineSourceMediaId = m.SourceMediaId.ToString();
                        m.SourceMediaId = null;
                    }
                    //removed the FileName.S3ObjectName - why do we care what the orignal was? but if you have to put it back
                    //don't mess with it if the contenttype is a text type.
                    m.OriginalFile = string.IsNullOrEmpty(m.OriginalFile) ? m.AudioUrl : m.OriginalFile;

                    string originalS3File = m.S3File ?? "";
                    p.HasSourceS3File = !string.IsNullOrEmpty(originalS3File);
                    if (originalS3File.Contains("://") || originalS3File.Contains('?'))
                        originalS3File = FileName.S3ObjectName(originalS3File);
                    p.OriginalS3File = originalS3File;
                    int oldPlan = m.PlanId;
                    m.PlanId = plan.Id;
                    //if it's not biblebrain or aquifer - make a copy
                    string audiourl = m.AudioUrl ?? "";
                    p.CentralCopy = audiourl.Contains("biblebrain") || audiourl.Contains("aquifer");
                    p.CopyIt = !p.CentralCopy && !(m.ContentType?.StartsWith("text") ?? false);
                    p.Overwrite = (m.S3Folder ?? "") != "" || m.SourceMedia != null;
                    p.TargetDir = CachedDirectoryName(m, dirByPlan);
                    try
                    {
                        if (archive != null)
                        {
                            //if we have a file we might not have the biblebrain or aquifer file
                            if (p.CopyIt || (p.CentralCopy && p.HasSourceS3File))
                            {
                                ZipArchiveEntry? entry = FindMediaEntry(archive, originalS3File, m.OriginalFile);
                                if (entry != null)
                                {
                                    MemoryStream ms = new(entry.Length is > 0 and < int.MaxValue ? (int)entry.Length : 0);
                                    using (Stream s = entry.Open())
                                        s.CopyTo(ms);
                                    p.Data = ms;
                                    batchBytes += ms.Length;
                                }
                            }
                        }
                        else if (p.CopyIt)
                        {
                            if (!sourceDirByPlan.TryGetValue(oldPlan, out string? sourceDir))
                            {
                                sourceDir = mediaService.DirectoryName(oldPlan);
                                sourceDirByPlan[oldPlan] = sourceDir;
                            }
                            p.SourceDir = sourceDir;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError(ex, "Read mediafile {id} {file}", id, originalS3File);
                    }
                    batch.Add(p);
                }
                if (batch.Count == 0)
                    continue;
                //2. parallel: S3 checks, uploads and copies
                await Task.WhenAll(batch.Select(p => CopyMediaToS3Async(p, suffix, archive != null)));
                //3. save the batch - rows and id map in one transaction, so a request killed at the time limit
                //can't leave rows the map doesn't know about (a resume would copy them again)
                //(the in-memory test database has no transactions)
                using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx =
                    dbContext.Database.IsRelational() ? dbContext.Database.BeginTransaction() : null)
                {
                    foreach (PendingMediaCopy p in batch)
                    {
                        p.M.ReadyToShare = false;
                        p.M.PublishTo = "{}";
                        p.M.PublishedAs = null;
                        p.M.DateUpdated = DateTime.UtcNow;
                        _ = dbContext.Mediafiles.Add(p.M);
                    }
                    dbContext.SaveChanges();
                    foreach (PendingMediaCopy p in batch)
                        SaveId(Tables.Mediafiles, p.Id, p.M.Id, mapKey, false);
                    dbContext.SaveChanges();
                    tx?.Commit();
                }
                foreach (PendingMediaCopy p in batch)
                    _ = oldmap.TryAdd(p.Id, p.M.Id);
                mediaCopiedThisRequest += batch.Count;
                TimeSpan elapsed = DateTime.Now - batchStart;
                if (batchBytes > 0 && elapsed.TotalSeconds > 0.5)
                    mediaBytesPerSecond = Math.Max(1_000_000, batchBytes / elapsed.TotalSeconds);
                if (elapsed > SlowestMediaCopy)
                    SlowestMediaCopy = elapsed;
            }
            return oldmap;
        }
        private void CopyPassagestatechanges(IList<Passagestatechange> lst)
        {
            foreach (Passagestatechange p in lst)
            {
                EntityEntry<Passagestatechange>? t = dbContext.Passagestatechanges.Add(
                    new Passagestatechange
                    {
                        PassageId= p.PassageId, // passageMap.GetValueOrDefault(p.PassageId),
                        State = p.State,
                        Comments = p.Comments,
                    });
            }
        }
        //Copy the file's groups into the org: the all users group maps to the org's all users group (and gets all
        //the imported users), any other group maps to the org's group of the same name, created if it isn't there.
        private void CopyGroups(IList<ResourceObject> lst, int orgid, string mapKey)
        {
            List<Group> orgGroups = [.. dbContext.Groups.Where(g => g.OwnerId == orgid && !g.Archived)];
            Group? allUsers = orgGroups.FirstOrDefault(g => g.AllUsers) ?? orgGroups.FirstOrDefault();
            foreach (ResourceObject ro in lst)
            {
                Group source = ResourceObjectToResource(ro, new Group(), mapKey);
                string oldId = ro.Id ?? "";
                if (oldId == "" || source.Archived)
                    continue;
                Group? target = source.AllUsers
                    ? allUsers
                    : orgGroups.FirstOrDefault(g => !g.AllUsers && g.Name == source.Name);
                if (target == null && !source.AllUsers)
                {
                    target = new Group()
                    {
                        Name = source.Name,
                        Abbreviation = source.Abbreviation,
                        AllUsers = false,
                        OwnerId = orgid,
                        Permissions = source.Permissions,
                        DateCreated = DateTime.UtcNow,
                        DateUpdated = DateTime.UtcNow,
                    };
                    _ = dbContext.Groups.Add(target);
                    dbContext.SaveChanges();
                    orgGroups.Add(target);
                }
                if (target != null)
                    SaveId(Tables.Groups, oldId, target.Id, mapKey, false);
            }
            dbContext.SaveChanges();
            if (allUsers != null)
                AddUsersToGroup(allUsers.Id, mapKey);
        }
        //members of the copied groups other than all users (all users already has everyone).
        //Users come from the user map (users matched by email; users not in this database map to whoever is importing).
        private void CopyGroupMemberships(IList<ResourceObject> lst, string mapKey)
        {
            IdMap groupMap = GetMap(Tables.Groups, mapKey);
            HashSet<int> otherGroups = [.. dbContext.Groups
                .Where(g => groupMap.Values.Contains(g.Id) && !g.AllUsers)
                .Select(g => g.Id)];
            if (otherGroups.Count == 0)
                return;
            int member = dbContext.Roles.Where(r => r.Rolename == RoleName.Member).FirstOrDefault()?.Id ?? 5;
            foreach (ResourceObject ro in lst)
            {
                Groupmembership gm = ResourceObjectToResource(ro, new Groupmembership(), "");
                if (gm.Archived)
                    continue;
                int? groupId = GetCopiedId(Tables.Groups, mapKey, gm.GroupId.ToString());
                int? userId = GetCopiedId(Tables.Users, mapKey, gm.UserId.ToString());
                if (groupId == null || userId == null || !otherGroups.Contains(groupId.Value))
                    continue;
                if (dbContext.Groupmemberships.Any(m => m.UserId == userId && m.GroupId == groupId && !m.Archived))
                    continue;
                _ = dbContext.Groupmemberships.Add(new Groupmembership()
                {
                    UserId = userId.Value,
                    GroupId = groupId.Value,
                    RoleId = gm.RoleId > 0 ? gm.RoleId : member,
                    Font = gm.Font,
                    FontSize = gm.FontSize,
                });
            }
            dbContext.SaveChanges();
        }
        private IdMap CopyDiscussions(List<Discussion> lst, DateTime? dtBail)
        {
            Dictionary<string, Discussion> map = [];
            for (int ix = 0; ix < lst.Count && (dtBail == null || DateTime.Now < dtBail); ix++)
            {
                Discussion d = lst[ix];
                string id = d.OfflineId ?? "error";

                d.DateUpdated = DateTime.UtcNow;
                EntityEntry<Discussion>? t = dbContext.Discussions.Add(d);
                map.Add(id, t.Entity);
            }
            dbContext.SaveChanges();
            IdMap result = [];
            foreach (KeyValuePair<string, Discussion> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }
        private IdMap CopyComments(List<Comment> lst, DateTime? dtBail)
        {
            Dictionary<string, Comment> map = [];
            //saving map just to keep track of where we are
            for (int ix = 0; ix < lst.Count && (dtBail == null || DateTime.Now < dtBail); ix++)
            {
                Comment c = lst[ix];
                string id = c.OfflineId ?? "error";
                c.DateUpdated = DateTime.UtcNow;
                EntityEntry<Comment> t = dbContext.Comments.Add(c);
                map.TryAdd(id, t.Entity);
            }
            dbContext.SaveChanges();
            IdMap result = [];
            foreach (KeyValuePair<string, Comment> kvp in map)
                result.TryAdd(kvp.Key, kvp.Value.Id);
            return result;
        }

        private IdMap GetMediafileMap(string newProjId)
        {
            MediafileMap ??= GetMap(Tables.Mediafiles, newProjId);
            return MediafileMap;
        }
        private IdMap GetUserMap(string newProjId)
        {
            UserMap ??= GetMap(Tables.Users, newProjId) ?? [];
            return UserMap;
        }
        private static IdMap MergeIdMaps(IdMap currentMap, IdMap newMap)
        {
            foreach (KeyValuePair<string, int> kvp in newMap)
            {
                _ = currentMap.TryAdd(kvp.Key, kvp.Value);
            }
            return currentMap;
        }
        private static string NormalizeTableName(string table)
        {
            if (!table.EndsWith('s'))
                table += "s";
            return table.ToLower();
        }
        private static string GetMappedIdCacheKey(string projId, string table)
        {
            return $"{projId}|{NormalizeTableName(table)}";
        }
        private IdMap GetCachedMap(string table, string newProjId)
        {
            string cacheKey = GetMappedIdCacheKey(newProjId, table);
            if (MappedIdCache.TryGetValue(cacheKey, out IdMap? cached))
                return cached;

            string sourceTable = NormalizeTableName(table);
            IdMap map = [];
            IQueryable<CopyProject> cps = dbContext.Copyprojects.Where(c => c.Newprojid == newProjId && c.Sourcetable == sourceTable);
            foreach (CopyProject cp in cps)
            {
                map.TryAdd(cp.Oldid, cp.Newid);
            }
            MappedIdCache[cacheKey] = map;
            return map;
        }
        private void SaveId(string table, string oldId, int newId, string mapKey, bool Save = true)
        {
            string sourceTable = NormalizeTableName(table);
            dbContext.Copyprojects.Add(new CopyProject()
            {
                Sourcetable = sourceTable,
                Newprojid = mapKey,
                Oldid = oldId,
                Newid = newId
            });
            _ = GetCachedMap(sourceTable, mapKey).TryAdd(oldId, newId);
            if (Save)
                dbContext.SaveChanges();
        }
        private void SaveMap(IdMap map, string table, string newProjId)
        {
            foreach (KeyValuePair<string, int> kvp in map)
            {
                SaveId(table, kvp.Key, kvp.Value, newProjId, false);
            }
            dbContext.SaveChanges();
        }
        private IdMap GetMap(string table, string newProjId)
        {
            return GetCachedMap(table, newProjId);
        }
        private HashSet<string> GetSourceIdsFromMap(string mapKey, string table, bool importedOnly = false)
        {
            string sourceTable = NormalizeTableName(table);
            IQueryable<CopyProject> mappings = dbContext.Copyprojects.Where(cp => cp.Newprojid == mapKey && cp.Sourcetable == sourceTable);
            if (importedOnly)
                mappings = mappings.Where(cp => cp.Newid > 0);
            HashSet<string> result = [.. mappings.Select(cp => cp.Oldid).Where(id => !string.IsNullOrEmpty(id))!];
            foreach (KeyValuePair<string, int> mapping in GetCachedMap(table, mapKey))
            {
                if (!string.IsNullOrEmpty(mapping.Key) && (!importedOnly || mapping.Value > 0))
                    result.Add(mapping.Key);
            }
            return result;
        }
        public void RemoveCopyProject(string projId)
        {
            foreach (CopyProject cp in dbContext.Copyprojects.Where(c => c.Newprojid == projId))
                dbContext.Remove(cp);
            dbContext.SaveChanges();
            foreach (string key in MappedIdCache.Keys.Where(k => k.StartsWith($"{projId}|", StringComparison.Ordinal)).ToList())
                MappedIdCache.Remove(key);
        }
        private int GetSingleId(string table, string projId)
        {
            string sourceTable = NormalizeTableName(table);
            CopyProject? cp = dbContext.Copyprojects.Where(c => c.Newprojid == projId && c.Sourcetable == sourceTable).FirstOrDefault();
            return cp?.Newid ?? 0;
        }
        private int? GetMappedId(string table, string projId, string? oldId)
        {
            if (projId == "" || string.IsNullOrEmpty(oldId))
                return null;
            IdMap map = GetCachedMap(table, projId);
            return map.TryGetValue(oldId, out int mappedId) ? mappedId : int.TryParse(oldId, out int id) ? id : null;
        }
        //like GetMappedId but never falls back to the old id - null if it wasn't copied
        private int? GetCopiedId(string table, string projId, string? oldId)
        {
            return (projId == "" || string.IsNullOrEmpty(oldId)) ? null : GetCachedMap(table, projId).TryGetValue(oldId, out int mappedId) ? mappedId : null;
        }
        //DEPRECATED
        private async Task<Fileresponse> ProcessImportCopyProjectDeprecatedAsync(
                Project sourceproject,
                bool sameOrg,
                int start,
                string? projId)
        {
            DateTime dtBail = DateTime.Now.AddSeconds(60);
            User currentuser = CurrentUser() ?? new User();
            IQueryable<Organization> sourceOrg = dbContext.Organizations.Where(o => o.Id == sourceproject.OrganizationId && !o.Archived);
            int orgid = sameOrg ? sourceOrg.FirstOrDefault()?.Id ?? 0 : 0;
            return await ProcessImportCopyProjectAsync(sourceproject, orgid, start, projId);
        }

        //soft deadline: the requested seconds, but never later than the lambda's real remaining time minus a reserve
        //(time spent before we got here - auth, cold start, loading the project - is already gone)
        private DateTime BailTime(int seconds, int reserveSeconds = LambdaReserveSeconds)
        {
            DateTime dt = DateTime.Now.AddSeconds(seconds);
            if (HttpContext?.Items.TryGetValue("LambdaContext", out object? ctx) == true && ctx is ILambdaContext lambdaContext)
            {
                DateTime hard = DateTime.Now.Add(lambdaContext.RemainingTime).AddSeconds(-reserveSeconds);
                if (hard < dt)
                    dt = hard;
            }
            return dt;
        }
        private async Task<Fileresponse> ProcessImportCopyProjectAsync(
                Project sourceproject,
                int orgId,
                int start,
                string? projId)
        {
            DateTime dtBail = BailTime(20);
            User currentuser = CurrentUser() ?? new User();
            bool sameOrg =  sourceproject.OrganizationId == orgId;
            IQueryable<Organization>? sourceOrg =  dbContext.Organizations.Where(o => o.Id == sourceproject.OrganizationId && !o.Archived);
            Organization? org = orgId > 0 ? dbContext.Organizations.Where(o => o.Id == orgId && !o.Archived).FirstOrDefault() : null;
            IQueryable<Plan> sourceplans = dbContext.Plans.Where(p=>p.ProjectId == sourceproject.Id && !p.Archived);
            Project project = new();
            Plan plan = new();
            string mapKey = projId??"";

            if (start == 0)
            {
                org ??= await CreateNewOrg(sourceOrg.FirstOrDefault() ?? throw new Exception("Org not found"), false, false, currentuser);
                project = CreateNewProject(sourceproject, false, org.Id, currentuser);
                plan = await CreateNewPlan(sourceplans.First(), project, currentuser);
                mapKey = project.Id.ToString();
                SaveId(Tables.Organizations, sourceproject.OrganizationId.ToString(), org.Id, mapKey);
                SaveId(Tables.Plans, sourceplans.First().Id.ToString(), plan.Id, mapKey);
                await dbContext.SaveChangesAsync();
            }
            else
            {
                org = dbContext.Organizations.Where(o => o.Id == GetSingleId(Tables.Organizations, mapKey)).FirstOrDefault();
                if (org == null)
                    return ErrorResponse("Can't find new organization", sourceproject.Name);
                //use tmpProj so project remains not nullable
                if (!int.TryParse(mapKey, out int newId))
                    newId = GetSingleId(Tables.Projects, mapKey);
                Project? tmpProj = dbContext.Projects.Where(p => p.Id == newId).FirstOrDefault();
                if (tmpProj == null)
                    return ErrorResponse("Can't find new project", sourceproject.Name);
                project = tmpProj;
                Plan? tmpPlan = dbContext.Plans.Where(p => p.ProjectId == newId && !p.Archived).FirstOrDefault();
                if (tmpPlan == null)
                    return ErrorResponse("Can't find new plan", sourceproject.Name);
                plan = tmpPlan;
            }
            HttpContext?.SetFP("copy project");
            try
            {
                int origPlan = sourceplans.First().Id;
                IQueryable<Section> sourcesections = dbContext.Sections.Where(x => x.PlanId == origPlan && !x.Archived).OrderBy(s => s.Id);
                IQueryable<Passage> sourcepassages = sourcesections.Join(dbContext.Passages, s => s.Id, p=> p.SectionId, (s, p) => p).Where(x => !x.Archived).OrderBy(p => p.Id);
                IQueryable<Sectionresource> sectionresources = SectionResources(sourcesections);


                IQueryable<Orgkeytermtarget> oktt = sameOrg ? dbContext.Orgkeytermtargets.Where(s => s.Id == -1) :
                                                              dbContext.Orgkeytermtargets.Where(s => s.OrganizationId == sourceproject.OrganizationId);
                IQueryable<Artifactcategory> categories = sameOrg ? dbContext.Artifactcategorys.Where(ac => ac.Id == -1) :
                                                                    dbContext.Artifactcategorys.Where(ac => !ac.Archived && ( ac.OrganizationId == null || ac.OrganizationId == sourceproject.OrganizationId));
                //Do not copy mediafiles for shared notes
                //IQueryable<VWProject> sharednotes = dbContext.VWProjects.Where(x => x.ProjectId == sourceproject.Id && x.SharedResourceId != null);
                IQueryable<Note> supportingNotes = dbContext.Notes.Where(n => n.Id == -1);
                //        .Join(sharednotes, n => n.ResourceId, sn => sn.SharedResourceId, (n, sn) => n);
                IQueryable<Intellectualproperty>? ip = sameOrg ? dbContext.IntellectualPropertys.Where(ip => ip.Id == -1) :
                                                                OrgIPs(dbContext.Organizations.Where(o => o.Id == sourceproject.OrganizationId));
                IQueryable<Bible>  orgBibles = dbContext.BiblesData.Where(b => b.Id == -1); //don't copy bibles data

                //ProjectMedia is expensive (PlanSourceMedia signs urls and saves) - only build it for the Mediafiles step, once
                List<Mediafile>? projectMedia = null;
                bool outOfTime = false;

                int ix = start;
                string status = "";
                while (!outOfTime && DateTime.Now < dtBail && ix < TableOrder.Count)
                {
                    string name = TableOrder.Keys.ElementAt(ix);
                    status = name;
                    switch (name)
                    {
                        case Tables.ArtifactCategorys:
                            if (!sameOrg)
                            {
                                List<Artifactcategory> acs = [.. categories.ToList().Select(c => new Artifactcategory
                                {
                                    OrganizationId = org.Id,
                                    Categoryname = c.Categoryname,
                                    Discussion = c.Discussion,
                                    Resource = c.Resource,
                                    Note = c.Note,
                                    OfflineTitleMediafileId = c.TitleMediafileId.ToString(),
                                    OfflineId = c.StringId,
                                    Specialuse = c.Specialuse,
                                    Color = c.Color
                                })];
                                SaveMap(CopyArtifactCategorys(acs, org.Id), name, mapKey);
                            }
                            ix++;
                            break;

                        case Tables.IntellectualPropertys: //I so mediafiles is done
                            if (!sameOrg)
                            {
                                //copy but change the organization to current org
                                List<Intellectualproperty> ips = [.. ip.ToList().Select(ip => new Intellectualproperty
                                {
                                    RightsHolder = ip.RightsHolder,
                                    Notes = ip.Notes,
                                    OfflineMediafileId = null,
                                    OrganizationId = org.Id,
                                    ReleaseMediafileId = GetMappedId(Tables.Mediafiles, mapKey, ip.ReleaseMediafileId.ToString()),
                                    OfflineId = ip.StringId,
                                })];
                                CopyIP(ips);
                            }
                            ix++;
                            break;

                        case Tables.OrgWorkflowSteps:
                            if (!sameOrg)
                            {
                                List<Orgworkflowstep> ows = [.. dbContext.Orgworkflowsteps.Where(s => s.OrganizationId == sourceproject.OrganizationId && !s.Archived).ToList().Select(s =>
                                new Orgworkflowstep
                                {
                                    OrganizationId= org.Id,
                                    Process = s.Process,
                                    Name = s.Name,
                                    Sequencenum= s.Sequencenum,
                                    Tool = s.Tool,
                                    Permissions = s.Permissions,  //will this need to be adapted???  TODO
                                    OfflineId = s.StringId,
                                })];
                                SaveMap(CopyOrgworkflowsteps(ows, org.Id), name, mapKey);
                            }
                            ix++;
                            break;
                        case Tables.OrgKeyTerms:
                            if (!sameOrg)
                            {
                                List<Orgkeyterm> oks = [.. dbContext.OrgKeytermsData.Where(a => a.OrganizationId == sourceproject.OrganizationId && !a.Archived).ToList().Select(s =>
                                    new Orgkeyterm
                                    {
                                        OrganizationId= org.Id,
                                        Term = s.Term,
                                        Domain = s.Domain,
                                        Definition = s.Definition,
                                        Category = s.Category,
                                        OfflineId = s.StringId
                                    })];
                                SaveMap(CopyOrgKeyTerms(oks, org.Id), name, mapKey);
                            }
                            ix++;
                            break;
                        case Tables.OrgKeyTermReferences:
                            if (!sameOrg)
                            {
                                List<Orgkeytermreference> ktr =[.. dbContext.Orgkeytermreferences
                                                                    .Join(dbContext.OrgKeytermsData.Where(a => a.OrganizationId == sourceproject.OrganizationId && !a.Archived),
                                                                    r => r.OrgkeytermId, t => t.Id, (r,t) => r).ToList().Select(s =>
                                    new Orgkeytermreference
                                    {
                                        OrgkeytermId = GetMappedId(Tables.OrgKeyTerms, mapKey, s.OrgkeytermId.ToString()) ?? 0,
                                        ProjectId = project.Id,
                                        SectionId = GetMappedId(Tables.Sections, mapKey, s.SectionId.ToString()) ?? 0,
                                        OfflineId = s.StringId
                                    })];
                                CopyOrgkeytermreferences(ktr);
                            }
                            ix++;
                            break;
                        case Tables.OrgKeyTermTargets:
                            if (!sameOrg)
                            {
                                List<Orgkeytermtarget> ktt =[.. dbContext.Orgkeytermtargets.Where(s => s.OrganizationId == sourceproject.OrganizationId).ToList().Select(s =>
                                        new Orgkeytermtarget
                                        {
                                            OrganizationId= org.Id,
                                            Term = s.Term,
                                            TermIndex = s.TermIndex,
                                            Target = s.Target,
                                            MediafileId = GetMediafileMap(mapKey).GetValueOrDefault(s.MediafileId),
                                            OfflineId = s.StringId
                                        })];
                                CopyOrgkeytermtargets(ktt);
                            }
                            ix++;
                            break;

                        case Tables.Sections:
                            IdMap sectmap =  GetMap(Tables.Sections, mapKey);
                            int totalCount = sourcesections.Count();
                            while (sectmap.Count < totalCount && DateTime.Now < dtBail)
                            {
                                List<Section> sourceSectionChunk = [.. sourcesections.Skip(sectmap.Count).Take(DataChunkSize)];

                                List<Section> sections =[.. sourceSectionChunk.Select(s =>
                                    new Section
                                    {
                                        Name = s.Name,
                                        PlanId = plan.Id,
                                        Sequencenum = s.Sequencenum,
                                        State = s.State,
                                        Level = s.Level,
                                        Published = false,
                                        PublishTo = "{}",
                                        OrganizationSchemeId = GetMappedId(Tables.OrganizationSchemes, mapKey, s.OrganizationSchemeId.ToString()), //permissions
                                        GroupId = null, //??permissions
                                        EditorId = null, //deprecated permissions
                                        TranscriberId  = null, //deprecated permissions
                                        //mediafiles haven't been done...so do titlemediafiles later
                                        OfflineTitleMediafileId = s.TitleMediafileId.ToString(),
                                        OfflineId = s.StringId
                                    })];
                                IdMap newids = CopySections(sections, plan.Id, dtBail);
                                SaveMap(newids, name, mapKey);
                                sectmap = MergeIdMaps(sectmap, newids);
                            }
                            if (sectmap.Count == totalCount)
                                ix++;
                            status = string.Format("{0} {1}/{2}", status, sectmap.Count, totalCount);
                            break;

                        case Tables.Passages:
                            IdMap psgmap =  GetMap(Tables.Passages, mapKey);
                            IQueryable<Passage> sourcepsg = sourcesections.Join(dbContext.Passages, s => s.Id, p=> p.SectionId, (s, p) => p).Where(x => !x.Archived);
                            int psgCount = sourcepsg.Count();
                            while (psgmap.Count < psgCount && DateTime.Now < dtBail)
                            {
                                List<Passage> sourcePassageChunk = [.. sourcepsg.Skip(psgmap.Count).Take(DataChunkSize)];

                                List<Passage> passages =[.. sourcePassageChunk.Select(p =>
                                new Passage
                                {
                                    Sequencenum = p.Sequencenum,
                                    Book = p.Book,
                                    Reference = p.Reference,
                                    Hold = p.Hold,
                                    Title = p.Title,
                                    SectionId = GetMappedId(Tables.Sections, mapKey, p.SectionId.ToString()) ?? 0,
                                    State = null,
                                    LastComment = "",
                                    PassagetypeId =  p.PassagetypeId,
                                    SharedResourceId = p.SharedResourceId, //from our db so just copy it
                                    OfflineId = p.StringId,
                                    StepComplete=p.StepComplete,
                                })];
                                IdMap newids = CopyPassages(passages, mapKey, dtBail);
                                SaveMap(newids, name, mapKey);
                                psgmap = MergeIdMaps(psgmap, newids);
                            }
                            if (psgmap.Count == psgCount)
                                ix++;
                            status = string.Format("{0} {1}/{2}", status, psgmap.Count, psgCount);
                            break;

                        case Tables.SectionResources:
                            IdMap srMap = GetMap(Tables.SectionResources, mapKey);
                            int srCount = sectionresources.Count();
                            while (srMap.Count < srCount && DateTime.Now < dtBail)
                            {
                                IEnumerable<Sectionresource> tmpchunk = sectionresources.Skip(srMap.Count).Take(DataChunkSize);
                                List<Sectionresource> srs = [.. tmpchunk.ToList().Select(r =>
                                new Sectionresource
                                {
                                    SequenceNum = r.SequenceNum,
                                    Description = r.Description,
                                    SectionId = GetMappedId(Tables.Sections, mapKey, r.SectionId.ToString()) ?? 0,
                                    MediafileId = GetMediafileMap(mapKey).GetValueOrDefault(r.MediafileId),
                                    PassageId = GetMappedId(Tables.Passages, mapKey, r.PassageId?.ToString()),
                                    OrgWorkflowStepId = !sameOrg ? GetMappedId(Tables.OrgWorkflowSteps, mapKey, r.OrgWorkflowStepId.ToString()) ?? 0 : r.OrgWorkflowStepId,
                                    OfflineId = r.StringId
                                })];
                                IdMap newids = CopySectionResources(srs, org.Id, project.Id, dtBail);
                                SaveMap(newids, name, mapKey);
                                srMap = MergeIdMaps(srMap, newids);
                            }
                            if (srMap.Count == srCount)
                                ix++;
                            else
                                status = string.Format("{0} {1}/{2}", status, srMap.Count, srCount);
                            break;

                        case Tables.SectionResourceUsers:
                            //don't copy the user completion info
                            ix++;
                            break;

                        case Tables.Mediafiles:
                            List<Mediafile> allSourceMedia = projectMedia ??= [.. ProjectMedia(oktt, categories, sectionresources, ip, sourceplans, supportingNotes, orgBibles)
                                                                .Where(m => m.PlanId == origPlan).Distinct()];
                            int totalMediaCount = allSourceMedia.Count;
                            IdMap mfMap = GetMediafileMap(mapKey);
                            while (mfMap.Count < totalMediaCount && DateTime.Now + SlowestMediaCopy < dtBail)
                            {
                                int skip = mfMap.Count;
                                IEnumerable<Mediafile> tmpchunk = allSourceMedia.Skip(skip).Take(MediafileChunkSize);
                                List<Mediafile> chunk = [..tmpchunk.Select(m =>
                                    new Mediafile
                                    {
                                        PassageId = GetMappedId(Tables.Passages, mapKey, m.PassageId?.ToString()),
                                        VersionNumber = Convert.ToBoolean(m.VersionNumber) ? m.VersionNumber : 1,
                                        AudioUrl = m.AudioUrl,
                                        EafUrl = m.EafUrl,
                                        Duration = m.Duration,
                                        ContentType = m.ContentType,
                                        //AudioQuality = m.AudioQuality,
                                        //TextQuality = m.TextQuality,
                                        Transcription = m.Transcription,
                                        PlanId = m.PlanId, //don't map this here - we need to know the old one to find the original file
                                        OriginalFile = m.OriginalFile ?? FileName.S3ObjectName(m.S3File ?? m.AudioUrl),
                                        Filesize = m.Filesize,
                                        Position = 0,
                                        Segments = m.Segments,
                                        Languagebcp47 = m.Languagebcp47,
                                        Link = Convert.ToBoolean(m.Link),
                                        PerformedBy = m.PerformedBy,
                                        ReadyToShare = false,
                                        SourceSegments = m.SourceSegments,
                                        Transcriptionstate = m.Transcriptionstate,
                                        Topic = m.Topic,
                                        S3Folder = m.S3Folder,
                                        S3File = m.S3File,
                                        PublishedAs = null,
                                        PublishTo = "{}",
                                        ArtifactTypeId = CheckValidId(m.ArtifactTypeId),
                                        ArtifactCategoryId = CheckValidId(m.ArtifactCategoryId) == null ? null :
                                                     sameOrg ? m.ArtifactCategoryId : GetMappedId(Tables.ArtifactCategorys, mapKey, m.ArtifactCategoryId.ToString()),
                                        //a resource passage outside the copied plan isn't copied - keep pointing at the original only if it's still live
                                        //(GetCopiedId, not GetMappedId, which would fall back to the original id without the live check)
                                        ResourcePassageId = CheckValidId(m.ResourcePassageId) == null ? null :
                                                     GetCopiedId(Tables.Passages, mapKey, m.ResourcePassageId?.ToString() ?? "")
                                                     ?? OriginalPassageId(m.ResourcePassageId),
                                        RecordedbyUser = m.RecordedbyUser ?? CurrentUser(),
                                        OfflineSourceMediaId = m.SourceMediaId?.ToString(),
                                        OfflineId = m.StringId,
                                    }
                                )];
                                mfMap = await CopyMediafilesAsync(chunk, plan, mapKey, dtBail, null);
                            }
                            MediafileMap = mfMap;
                            if (mfMap.Count == totalMediaCount)
                                ix++;
                            else
                            {
                                status = string.Format("{0} {1}/{2}", status, mfMap.Count, totalMediaCount);
                                outOfTime = true; //not enough time left for another copy - return and let the client call again
                            }
                            break;

                        case Tables.Mediareplacements:
                            IdMap mrMap = GetMap(Tables.Mediareplacements, mapKey);
                            IQueryable<Mediareplacement> sourceMediareplacements = dbContext.MediareplacementsData
                                .Join(sourcepassages, mr => mr.PassageId, p => p.Id, (mr, p) => mr)
                                .Where(x => !x.Archived)
                                .OrderBy(x => x.Id);
                            int totalMediareplacementCount = sourceMediareplacements.Count();
                            while (mrMap.Count < totalMediareplacementCount && DateTime.Now < dtBail)
                            {
                                List<Mediareplacement> sourceChunk = [.. sourceMediareplacements.Skip(mrMap.Count).Take(DataChunkSize)];
                                List<Mediareplacement> chunk = [.. sourceChunk.Select(mr =>
                                {
                                    int? mappedOutput = mr.OutputMediafileId == null
                                        ? null
                                        : GetMediafileMap(mapKey).GetValueOrDefault(mr.OutputMediafileId ?? 0);
                                    return new Mediareplacement
                                    {
                                        Passage = null!,
                                        ReplacementMediafile = null!,
                                        PassageId = GetMappedId(Tables.Passages, mapKey, mr.PassageId.ToString()) ?? 0,
                                        ReplacementMediafileId = GetMediafileMap(mapKey).GetValueOrDefault(mr.ReplacementMediafileId),
                                        OutputMediafileId = mappedOutput > 0 ? mappedOutput : null,
                                        SelectionStart = mr.SelectionStart,
                                        SelectionEnd = mr.SelectionEnd,
                                        OfflineId = mr.StringId,
                                    };
                                })];
                                IdMap newIds = CopyMediareplacements(chunk, dtBail);
                                SaveMap(newIds, name, mapKey);
                                mrMap = MergeIdMaps(mrMap, newIds);
                            }
                            if (mrMap.Count == totalMediareplacementCount)
                                ix++;
                            else
                                status = string.Format("{0} {1}/{2}", status, mrMap.Count, totalMediareplacementCount);
                            break;

                        case Tables.PassageStateChanges:
                            //don't copy the passage state changes
                            ix++;
                            break;

                        case Tables.Discussions:
                            IQueryable<Discussion> sourcedesc = PlanDiscussions(PlanMedia(sourceplans));
                            int desccount = sourcedesc.Count();
                            IdMap dmap = GetMap(Tables.Discussions, mapKey);
                            while (dmap.Count < desccount && DateTime.Now < dtBail)
                            {
                                int skip = dmap.Count;
                                List<Discussion> sourceDiscussionChunk = [.. sourcedesc.Skip(skip).Take(DataChunkSize)];

                                List<Discussion> discussions =[.. sourceDiscussionChunk.Select(d =>
                                new Discussion
                                {
                                    ArtifactCategoryId = CheckValidId(d.ArtifactCategoryId) == null ? null : sameOrg ? d.ArtifactCategoryId : GetMappedId(Tables.ArtifactCategorys, mapKey, d.ArtifactCategoryId.ToString() ?? ""),
                                    MediafileId = CheckValidId(d.MediafileId) == null ? null : GetMediafileMap(mapKey).GetValueOrDefault(d.MediafileId),
                                    OrgWorkflowStepId = CheckValidId(d.OrgWorkflowStepId) == null ? throw new ArgumentException("Invalid OrgWorkflowStepId") : sameOrg ? d.OrgWorkflowStepId : GetMappedId(Tables.OrgWorkflowSteps, mapKey, d.OrgWorkflowStepId.ToString() ?? "") ?? 0,
                                    GroupId = sameOrg ? CheckValidId(d.GroupId) : null,
                                    Resolved = d.Resolved,
                                    Segments = d.Segments,
                                    Subject = d.Subject,
                                    UserId = GetMappedId(Tables.Users, mapKey, d.User?.Id.ToString()) ?? d.User?.Id,
                                    DateCreated = d.DateCreated,
                                    DateUpdated = DateTime.UtcNow,
                                    OfflineId = d.StringId,
                                 })];
                                IdMap newids = CopyDiscussions(discussions,  dtBail);
                                SaveMap(newids, name, mapKey);
                                dmap = MergeIdMaps(dmap, newids);
                            }
                            if (dmap.Count == desccount)
                                ix++;
                            else
                                status = string.Format("{0} {1}/{2}", status, dmap.Count, desccount);

                            break;

                        case Tables.Comments:
                            IQueryable<Comment> sourcecomments = dbContext.Comments
                                .Join(PlanDiscussions(PlanMedia(sourceplans)), c => c.DiscussionId, d => d.Id, (c, d) => c)
                                .Where(x => !x.Archived);
                            int commentsCount = sourcecomments.Count();
                            IdMap cmap = GetMap(Tables.Comments, mapKey);
                            while (cmap.Count < commentsCount && DateTime.Now < dtBail)
                            {
                                int skip = cmap.Count;
                                List<Comment> sourceCommentChunk = [.. sourcecomments.Skip(skip).Take(DataChunkSize)];
                                List<Comment> comments = [.. sourceCommentChunk.Select(c =>
                                new Comment
                                {
                                    DiscussionId = GetMappedId(Tables.Discussions, mapKey, c.DiscussionId.ToString()) ?? 0,
                                    MediafileId = GetMappedId(Tables.Mediafiles, mapKey, c.MediafileId?.ToString() ?? ""),
                                    OfflineMediafileId = null,
                                    OfflineDiscussionId = null,
                                    CommentText = c.CommentText,
                                    Visible = c.Visible,
                                    OfflineId = c.StringId,
                                    CreatorUserId = GetMappedId(Tables.Users, mapKey, (c.CreatorUserId ?? currentuser.Id).ToString())
                                })];
                                IdMap newids = CopyComments(comments,  dtBail);
                                SaveMap(newids, name, mapKey);
                                cmap = MergeIdMaps(cmap, newids);
                            }
                            if (cmap.Count == commentsCount)
                                ix++;
                            else
                                status = string.Format("{0} {1}/{2}", status, cmap.Count, commentsCount);
                            break;

                        case Tables.Graphics:
                            IQueryable<Graphic> allGraphics = dbContext.Graphics.Where(g => g.OrganizationId == sourceproject.OrganizationId && !g.Archived);
                            int graphicsCount = allGraphics.Count();
                            IdMap gmap = GetMap(name, mapKey);
                            while (gmap.Count < graphicsCount && DateTime.Now < dtBail)
                            {
                                List<Graphic> sourceGraphicChunk = [.. allGraphics.Skip(gmap.Count).Take(DataChunkSize)];
                                List<Graphic> graphics = [.. sourceGraphicChunk.Select(g =>
                                new Graphic
                                {
                                    OrganizationId = org.Id,
                                    MediafileId = GetMappedId(Tables.Mediafiles, mapKey, g.MediafileId.ToString()),
                                    ResourceType = g.ResourceType,
                                    ResourceId = g.ResourceId,
                                    Info = g.Info,
                                    OfflineId = g.StringId,
                                })];
                                gmap = CopyGraphics(graphics, mapKey, gmap, dtBail);
                            }
                            if (gmap.Count == graphicsCount)
                                ix++;
                            else
                                status = string.Format("{0} {1}/{2}", status, gmap.Count, graphicsCount);
                            break;

                        case Tables.OrganizationSchemes:
                            if (!sameOrg)
                            {
                                List<Organizationscheme> oslist = [.. dbContext.Organizationschemes.Where(s => s.OrganizationId == sourceproject.OrganizationId && !s.Archived).ToList().Select(s =>
                                    new Organizationscheme
                                    {
                                        OrganizationId= org.Id,
                                        Name = s.Name,
                                        OfflineId = s.StringId,
                                    })];
                                SaveMap(CopyOrgSchemes(oslist, org.Id), name, mapKey);
                            }
                            ix++;
                            break;

                        case Tables.OrganizationSchemeSteps:
                            if (!sameOrg)
                            {
                                List<Organizationschemestep> ossList = [.. dbContext.Organizationschemesteps
                                                                            .Join(dbContext.Organizationschemes.Where(s => s.OrganizationId == sourceproject.OrganizationId && !s.Archived),
                                                                            s => s.OrganizationschemeId, os => os.Id,
                                                                            (s, os) => s).Where(s => !s.Archived).ToList().Select(s =>
                                    new Organizationschemestep
                                    {
                                        OrganizationschemeId = GetMappedId(Tables.OrganizationSchemes, mapKey, s.OrganizationschemeId.ToString()) ?? 0,
                                        OrgWorkflowStepId = GetMappedId(Tables.OrgWorkflowSteps, mapKey, s.OrgWorkflowStepId.ToString()) ?? 0,
                                        UserId = GetMappedId(Tables.Users, mapKey, s.UserId?.ToString()),
                                        GroupId = GetMappedId(Tables.Groups, mapKey, s.GroupId?.ToString()),
                                        OfflineId = s.StringId
                                    })];
                                CopyOrgSchemeSteps(ossList);
                            }
                            ix++;
                            break;

                        //we are on same database so don't need to copy shared ones but we do need to copy project notes
                        case Tables.SharedResources:
                            IQueryable<Sharedresource> sourceSharedResources = dbContext.Sharedresources
                                .Join(sourcepassages, sr => sr.PassageId, p => p.Id, (sr, p) => sr)
                                .Where(sr => !sr.Archived).OrderBy(sr => sr.Id);
                            int shrCount = sourceSharedResources.Count();
                            IdMap shrMap = GetMap(Tables.SharedResources, mapKey);
                            while (shrMap.Count < shrCount && DateTime.Now < dtBail)
                            {
                                int skip = shrMap.Count;
                                List<Sharedresource> sourceSharedResourceChunk = [.. sourceSharedResources.Skip(skip).Take(DataChunkSize)];
                                List<Sharedresource> srList = [.. sourceSharedResourceChunk.Select(sr =>
                                    new Sharedresource
                                    {
                                        PassageId = GetMappedId(Tables.Passages, mapKey, sr.PassageId?.ToString()),
                                        //ClusterId = clusterId,
                                        Title = sr.Title,
                                        Description = sr.Description,
                                        Languagebcp47 = sr.Languagebcp47,
                                        TermsOfUse = sr.TermsOfUse,
                                        Keywords = sr.Keywords,
                                        ArtifactCategoryId = GetMappedId(Tables.ArtifactCategorys, mapKey, sr.ArtifactCategoryId?.ToString()),
                                        TitleMediafileId = GetMappedId(Tables.Mediafiles, mapKey, sr.TitleMediafileId?.ToString()),
                                        Note = sr.Note,
                                        LinkUrl = sr.LinkUrl,
                                        OfflineId = sr.StringId,
                                    })];
                                IdMap newids = CopySharedResources(srList, shrMap, dtBail);
                                SaveMap(newids, name, mapKey);
                                shrMap = MergeIdMaps(shrMap, newids);
                            }
                            if (shrMap.Count == shrCount)
                                ix++;
                            else
                                status = string.Format("{0} {1}/{2}", status, shrMap.Count, shrCount);
                            break;

                        case Tables.SharedResourceReferences:
#pragma warning disable CS8602 // Dereference of a possibly null reference.  I know Sharedresource won't be null
                            List<Sharedresourcereference> srrList = [.. dbContext.SharedresourcereferencesData
                                                            .Join(sourcepassages, srr => srr.SharedResource.PassageId, p => p.Id, (srr, p) => srr)
                                                            .Where(srr => !srr.Archived).ToList().Select(srr =>
                                                                        new Sharedresourcereference
                                                                {
                                                                    SharedResourceId = GetMappedId(Tables.SharedResources, mapKey, srr.SharedResourceId.ToString()) ?? 0,
                                                                    Book = srr.Book,
                                                                    Chapter = srr.Chapter,
                                                                    Verses = srr.Verses,
                                                                    OfflineId = srr.StringId,
                                                                })];
#pragma warning restore CS8602 // Dereference of a possibly null reference.
                            CopySharedResourceReferences(srrList);
                            ix++;
                            break;

                        default:
                            ix++;
                            break;
                    }
                }
                _ = dbContext.SaveChanges();
                bool complete = ix >= TableOrder.Count;
                if (complete)
                {
                    complete = FixEarlyIds(mapKey, dtBail, sameDatabase: true);
                }
                return new Fileresponse()
                {
                    Id = complete ? -1 : ix,
                    Message = complete ? string.Format("{0}: {1}", org.Name, project.Name) : status,
                    FileURL = mapKey.ToString(),
                    Status = HttpStatusCode.OK,
                    ContentType = "application/ptf",
                };

            }
            catch (Exception ex)
            {
                return ErrorResponse(
                    ex.Message
                        + (
                            ex.InnerException != null && ex.InnerException.Message != ""
                                ? "=>" + ex.InnerException.Message
                                : ""
                        ),
                    mapKey.ToString()
                );
            }

        }
        private int? OriginalPassageId(int? id) =>
            id != null && dbContext.Passages.Any(p => p.Id == id && !p.Archived) ? id : null;
        private int? OriginalSourceMediaId(string? sourceId) =>
            int.TryParse(sourceId, out int id) && dbContext.Mediafiles.Any(m => m.Id == id && !m.Archived) ? id : null;
        //sameDatabase: the source ids belong to this database (project copy), not an archive that may come from another server
        //id-map marker (not a table): this import's render sources are set
        private const string RenderSourcesFixed = "rendersourcesfixed";
        //archiveRenderSources: for a file import, reads the recordings' original render sources (see FixRenderSources).
        //Only called when that step runs - it inflates and parses the whole media entry.
        private bool FixEarlyIds(string mapKey, DateTime dtBail, bool sameDatabase = false, Func<IReadOnlyDictionary<string, string>>? archiveRenderSources = null)
        {
            //These tables are processed before mediafiles so update their titles now
            //fix the title media for artifact categories
            List<Artifactcategory> cats = [.. dbContext.Copyprojects.Where(c => c.Sourcetable == Tables.ArtifactCategorys && c.Newprojid == mapKey)
                                           .Join(dbContext.Artifactcategorys, cp => cp.Newid, ac => ac.Id, (cp, ac) => ac).Where(ac => ac.OfflineTitleMediafileId != null)];
            cats.ForEach(n => {
                n.TitleMediafileId = GetMappedId(Tables.Mediafiles, mapKey, n.OfflineTitleMediafileId);
            });
            dbContext.Artifactcategorys.UpdateRange(cats);
            if (DateTime.Now > dtBail)
                return false;
            List<Section> sections = [.. dbContext.Copyprojects.Where(c => c.Sourcetable == Tables.Sections && c.Newprojid == mapKey)
                                       .Join(dbContext.Sections, cp => cp.Newid, s => s.Id, (cp, s) => s).Where(s => s.OfflineTitleMediafileId != null)];
            //title media must be in the section's own plan - if it wasn't copied (ex. archived) don't point back to the source project's mediafile
            sections.ForEach(n => {
                n.TitleMediafileId = GetCopiedId(Tables.Mediafiles, mapKey, n.OfflineTitleMediafileId);
            });
            dbContext.Sections.UpdateRange(sections);
            if (DateTime.Now > dtBail)
                return false;
            List<Sharedresource> resources = [.. dbContext.Copyprojects.Where(c => c.Sourcetable == Tables.SharedResources && c.Newprojid == mapKey)
                                       .Join(dbContext.Sharedresources, cp => cp.Newid, s => s.Id, (cp, s) => s).Where(s => s.OfflineTitleMediafileId != null)];
            resources.ForEach(n => {
                n.TitleMediafileId = GetMappedId(Tables.Mediafiles, mapKey, n.OfflineTitleMediafileId);
            });
            dbContext.Sharedresources.UpdateRange(resources);
            if (DateTime.Now > dtBail)
                return false;
            if (DateTime.Now > dtBail)
                return false;

            List<Passage> psgs =  [.. dbContext.Copyprojects.Where(c => c.Sourcetable == Tables.Passages && c.Newprojid == mapKey)
                                        .Join(dbContext.Passages, cp => cp.Newid, m => m.Id, (cp, m) => m).Where(m => m.OfflineSharedResourceId != null)];
            psgs.ForEach(p => p.SharedResourceId = GetMappedId(Tables.SharedResources, mapKey, p.OfflineSharedResourceId));
            dbContext.Passages.UpdateRange(psgs);
            if (DateTime.Now > dtBail)
                return false;

            //I may not need to do this because it's handled in UpdateOfflineIds...
            //internalization resources from general resource...
            List<Mediafile> mediafiles = [.. dbContext.Copyprojects.Where(c => c.Sourcetable == Tables.Mediafiles && c.Newprojid == mapKey)
                                        .Join(dbContext.Mediafiles, cp => cp.Newid, m => m.Id, (cp, m) => m).Where(m => m.OfflineSourceMediaId != null)];
            mediafiles.ForEach(m => m.SourceMediaId = sameDatabase
                //source media outside the copied plan isn't copied - keep pointing at the original only if it's still live
                ? GetCopiedId(Tables.Mediafiles, mapKey, m.OfflineSourceMediaId) ?? OriginalSourceMediaId(m.OfflineSourceMediaId)
                //from a file (possibly another db) an id that wasn't copied is meaningless, so leave it null
                : GetCopiedId(Tables.Mediafiles, mapKey, m.OfflineSourceMediaId));

            dbContext.Mediafiles.UpdateRange(mediafiles);
            if (DateTime.Now > dtBail)
                return false;

            //once per import: a retried finalization finds the marker and doesn't reread the archive's media entry.
            //The marker is saved with the render sources, so it's only there if they were.
            if (GetSingleId(RenderSourcesFixed, mapKey) == 0)
            {
                FixRenderSources(mapKey, sameDatabase ? SourceRenderSources(mapKey) : archiveRenderSources?.Invoke() ?? new Dictionary<string, string>(), sameDatabase);
                SaveId(RenderSourcesFixed, "done", 1, mapKey, false);
            }

            dbContext.SaveChanges();
            return DateTime.Now <= dtBail && UpdateOfflineIds(dtBail, GetSingleId(Tables.Plans, mapKey));
        }

        //Render sources are set here, once every recording has a mapping: the export adds referenced media in id order,
        //so a render source can be later in the same chunk, and the chunk is read before any of it is saved.
        //renderSources: original recording id -> its original render source id.
        //They resolve only through the import map - never to a destination row that merely shares the old id.
        //In the same database, a render source that wasn't copied keeps pointing at the original if it's still live.
        private void FixRenderSources(string mapKey, IReadOnlyDictionary<string, string> renderSources, bool sameDatabase)
        {
            Dictionary<int, string> renderByNewId = [];
            foreach ((string oldId, string oldRenderId) in renderSources)
                if (GetCopiedId(Tables.Mediafiles, mapKey, oldId) is int newId)
                    renderByNewId[newId] = oldRenderId;
            if (renderByNewId.Count == 0)
                return;
            List<int> newIds = [.. renderByNewId.Keys];
            foreach (Mediafile m in dbContext.Mediafiles.Where(m => newIds.Contains(m.Id)))
            {
                string oldRenderId = renderByNewId[m.Id];
                int? renderId = GetCopiedId(Tables.Mediafiles, mapKey, oldRenderId)
                    ?? (sameDatabase ? OriginalSourceMediaId(oldRenderId) : null);
                if (m.RenderSourceMediaId != renderId)
                {
                    m.RenderSourceMediaId = renderId;
                    m.RenderSourceMedia = null;
                }
            }
        }
        //project copy: the copied recordings' original render sources, from the source rows
        private Dictionary<string, string> SourceRenderSources(string mapKey)
        {
            List<int> oldIds = [.. GetCachedMap(Tables.Mediafiles, mapKey).Keys
                .Select(k => int.TryParse(k, out int id) ? id : 0).Where(id => id > 0)];
            return oldIds.Count == 0 ? [] : dbContext.Mediafiles
                .Where(m => oldIds.Contains(m.Id) && m.RenderSourceMediaId != null)
                .Select(m => new { m.Id, m.RenderSourceMediaId })
                .ToList()
                .ToDictionary(m => m.Id.ToString(), m => m.RenderSourceMediaId!.Value.ToString());
        }
        //file import: the recordings' original render sources, read back from the archive's mediafiles entry
        private Dictionary<string, string> ArchiveRenderSources(ZipArchive archive)
        {
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e => e.FullName.StartsWith("data")
                && e.Name.Length > 2 && Path.GetFileNameWithoutExtension(e.Name[2..]) == Tables.Mediafiles);
            if (entry == null)
                return [];
            using StreamReader reader = new(entry.Open());
            IList<ResourceObject>? lst = JsonSerializer.Deserialize<Document>(reader.ReadToEnd(), options.SerializerReadOptions)?.Data.ManyValue;
            Dictionary<string, string> renderSources = [];
            foreach (ResourceObject ro in lst ?? [])
            {
                string renderId = GetRelationshipOrAttributeId<Mediafile>(ro, "render-source-media", "render-source-media-id", "renderSourceMediaId");
                if (!string.IsNullOrEmpty(ro.Id) && !string.IsNullOrEmpty(renderId) && renderId != "0")
                    renderSources[ro.Id] = renderId;
            }
            return renderSources;
        }

        public async Task<Fileresponse> ProcessImportCopyFileAsync(
                ZipArchive archive,
                int existingOrgId,
                string sFile,
                int start,
                string? myMapKey)
        {
            //can't wait for a new project id since we have to process 20 entries before then
            //use
            //give myself 15 seconds to get as much as I can...
            //15s, or less if a cold start already used some of the lambda's 29s: a step started just before
            //the cutoff can take several seconds (media batches may run 8s past it), so keep 14s in reserve
            DateTime dtBail = BailTime(15, 14);
            User currentuser = CurrentUser() ?? new User();
            string name = "";
            try
            {
                HttpContext?.SetFP("import");

                Project? fileproject = ReadFileProject(archive);
                //fetch the project if from our db
                Project? sourceproject = GetFileProject(archive); //don't pass in the mapKey here.  we don't want the org mapped yet.

                string mapKey = myMapKey ?? $"{sourceproject?.OfflineId}{DateTime.Now.Ticks}";

                bool newOrg = (existingOrgId == 0);
                bool sameOrg = !newOrg && sourceproject?.OrganizationId == existingOrgId;

                if (start == 0)
                {
                    DateTime? sourceDate = CheckSILTranscriber(archive);
                    if (sourceDate == null)
                        return ErrorResponse("SILTranscriber not present", sFile);
                    Organization? fileorg = ReadFileOrganization(archive);
                    if (existingOrgId == 0 && fileorg == null)
                        return ErrorResponse("No organization found in file", sFile);
                    if (sourceproject == null)
                        return ErrorResponse("No project found in file", sFile);
                }

                IJsonApiOptions options = new JsonApiOptions();
                bool complete = true;
                int orgid = existingOrgId > 0 ? existingOrgId : mapKey != "" ? GetSingleId(Tables.Organizations, mapKey) : 0;
                Project? project = null;
                Plan? plan = null;
                string status = "";
                int entryNum = start;
                Organization? sourceFileOrganization = ReadFileOrganization(archive);
                int sourceOrgId = sourceproject?.OrganizationId > 0
                    ? sourceproject.OrganizationId
                    : fileproject?.OrganizationId > 0
                        ? fileproject.OrganizationId
                        : (int.TryParse(sourceFileOrganization?.OfflineId ?? sourceFileOrganization?.StringId, out int parsedSourceOrgId) ? parsedSourceOrgId : 0);
                string sourceProjectId = fileproject?.OfflineId ?? fileproject?.StringId ?? fileproject?.Id.ToString() ?? "";
                List<ResourceObject>? sourceOrgSchemes = null;
                Dictionary<string, ResourceObject>? sourceArtifactCategories = null;
                HashSet<string> sourceOrgSchemeIds = [];
                HashSet<string> sourceProjectSectionIds = [];
                HashSet<string> sourceProjectPassageIds = [];
                HashSet<string> sourceProjectSectionResourceIds = [];
                HashSet<string> sourceProjectSharedResourceIds = [];
                foreach (ZipArchiveEntry entry in archive.Entries
                    .Where(e => e.FullName.StartsWith("data"))
                    .OrderBy(e => e.Name)
                    .Skip(start))
                {
                    entryNum++;
                    int thisEntry = entryNum;
                    name = Path.GetFileNameWithoutExtension(entry.Name[2..]);
                    //Logger.LogCritical("{n} {cl} {l}", entry.FullName, entry.CompressedLength, entry.Length);
                    string? json = new StreamReader(entry.Open()).ReadToEnd();
                    Document? doc = JsonSerializer.Deserialize<Document>(
                            json,
                            options.SerializerReadOptions
                        );
                    IList<ResourceObject>? lst = doc?.Data.ManyValue;
                    if (lst != null)
                        lst = [.. lst.DistinctBy(ro => ro.Id ?? "")];
                    if (doc == null || lst == null)
                        continue;
                    status = $"{entryNum}/{archive.Entries.Count}";
#pragma warning disable CS8604 // Possible null reference argument.
                    switch (name)
                    {
                        case Tables.Users:
                            List<User> users = [];
                            foreach (ResourceObject ro in lst)
                                users.Add(ResourceObjectToResource(ro, new User(), mapKey));
                            UserMap = MapUsers(users);
                            SaveMap(UserMap, name, mapKey);
                            break;
                        case Tables.ActivityStates:
                            List<Activitystate> acs = [];
                            foreach (ResourceObject ro in lst)
                                acs.Add(ResourceObjectToResource(ro, new Activitystate(), mapKey));
                            SaveMap(MapActivityStates(acs), name, mapKey);
                            break;
                        case Tables.Integrations:
                            List<Integration> records = [];
                            foreach (ResourceObject ro in lst)
                                records.Add(ResourceObjectToResource(ro, new Integration(), mapKey));
                            SaveMap(MapIntegrations(records), name, mapKey);
                            break;
                        case Tables.Organizations:
                            Organization org = ResourceObjectToResource(lst[0], new Organization(), mapKey);
                            if (newOrg)
                            {
                                Organization neworg = await CreateNewOrg(org, true, true, currentuser);
                                SaveId(name, org.OfflineId, neworg.Id, mapKey);
                                orgid = neworg.Id;
                            }
                            else
                                SaveId(name, org.OfflineId, existingOrgId, mapKey);

                            //add all users to the org (users already in this database - the file's other users are not invited)
                            AddUsersToOrg(orgid, mapKey);
                            dbContext.SaveChanges();

                            break;
                        case Tables.PassageTypes:
                            List<Passagetype> pts = [];
                            foreach (ResourceObject ro in lst)
                                pts.Add(ResourceObjectToResource(ro, new Passagetype(), mapKey));
                            SaveMap(MapPassageTypes(pts), name, mapKey);
                            break;
                        case Tables.PlanTypes:
                            List <Plantype> plts = [];
                            foreach (ResourceObject ro in lst)
                                plts.Add(ResourceObjectToResource(ro, new Plantype(), mapKey));
                            SaveMap(MapPlanTypes(plts), name, mapKey);
                            break;
                        case Tables.ProjectTypes:
                            List <Projecttype> prts = [];
                            foreach (ResourceObject ro in lst)
                                prts.Add(ResourceObjectToResource(ro, new Projecttype(), mapKey));
                            SaveMap(MapProjectTypes(prts), name, mapKey);
                            break;
                        case Tables.Roles:
                            List <Role> roles = [];
                            foreach (ResourceObject ro in lst)
                                roles.Add(ResourceObjectToResource(ro, new Role(), mapKey));
                            SaveMap(MapRoles(roles), name, mapKey);
                            break;
                        case Tables.WorkflowSteps:
                            List <Workflowstep> workflowsteps = [];
                            foreach (ResourceObject ro in lst)
                                workflowsteps.Add(ResourceObjectToResource(ro, new Workflowstep(), mapKey));
                            SaveMap(MapWorkflowsteps(workflowsteps), name, mapKey);
                            break;
                        case Tables.ArtifactCategorys:
                            List<Artifactcategory> ac = [];
                            if (orgid == 0)
                                throw new Exception("No Org in ArtifactCategory");
                            sourceArtifactCategories = [];
                            foreach (ResourceObject ro in lst)
                            {
                                if (!string.IsNullOrEmpty(ro.Id))
                                    sourceArtifactCategories[ro.Id] = ro;
                                Artifactcategory category = ResourceObjectToResource(ro, new Artifactcategory(), mapKey);
                                if (category.OrganizationId != orgid)
                                    continue;
                                ac.Add(category);
                            }
                            SaveMap(CopyArtifactCategorys(ac, orgid), name, mapKey);
                            break;

                        case Tables.ArtifactTypes:
                            SaveMap(MapArtifactTypes(lst, mapKey), name, mapKey);
                            break;

                        case Tables.Groups:
                            if (orgid == 0)
                                throw new Exception("No Org in Groups");
                            CopyGroups(lst, orgid, mapKey);
                            break;
                        case Tables.OrganizationMemberships:
                            //ignore - we already added all our users to the org
                            continue;

                        case Tables.OrgWorkflowSteps:
                            List<Orgworkflowstep> owlst = [];
                            foreach (ResourceObject ro in lst)
                                owlst.Add(ResourceObjectToResource(ro, new Orgworkflowstep(), mapKey));
                            owlst = [.. owlst.Where(s => s.OrganizationId == orgid)];
                            SaveMap(CopyOrgworkflowsteps(owlst, orgid), name, mapKey);
                            break;

                        case Tables.GroupMemberships:
                            //all our users are already in the all users group - copy the members of the other groups
                            CopyGroupMemberships(lst, mapKey);
                            break;

                        case Tables.Projects:
                            Project p = ResourceObjectToResource(lst.First(), new Project(), mapKey);
                            project = CreateNewProject(p, true, orgid, currentuser);
                            SaveId(Tables.Projects, p.OfflineId, project.Id, mapKey);
                            break;


                        case Tables.IntellectualPropertys:
                            //copy but change the organization to current org
                            List<Intellectualproperty> iplst = [];
                            foreach (ResourceObject ro in lst)
                                iplst.Add(ResourceObjectToResource(ro, new Intellectualproperty(), mapKey));
                            CopyIP(iplst);
                            break;


                        case Tables.Plans:
                            if (project is null)
                            {
                                int id = GetSingleId(Tables.Projects, mapKey);
                                project = dbContext.Projects.Find(id);
                            }
                            List<Plan> planlst = [.. lst.Select(ro => ResourceObjectToResource(ro, new Plan(), mapKey))];
                            Plan? sourceplan = planlst.Find(p => p.Project?.Id == project?.Id) ?? throw new Exception("Plan not found for project");
                            sourceplan.Flat = false; //force hierarchical so it can be published;
                            plan = await CreateNewPlan(sourceplan, project, currentuser);
                            SaveId(Tables.Plans, sourceplan.OfflineId, plan.Id, mapKey);
                            break;

                        case Tables.Sections:
                            if (plan is null)
                            {
                                int id = GetSingleId(Tables.Plans, mapKey);
                                plan = dbContext.Plans.Find(id);
                            }
                            IdMap smap = GetMap(name, mapKey);
                            int sectionTotal = lst.Count;
                            List<ResourceObject> pendingSections = [.. lst.Where(ro => !smap.ContainsKey(ro.Id ?? ""))];

                            while (pendingSections.Count > 0 && DateTime.Now < dtBail)
                            {
                                List<ResourceObject> tmpchunk = [.. pendingSections.Take(DataChunkSize)];
                                List<Section> slst = [.. tmpchunk
                                    .Select(ro => ResourceObjectToResource(ro, new Section(), mapKey))];
                                IdMap newIds = CopySections(slst, plan?.Id ?? 0, dtBail);
                                SaveMap(newIds, name, mapKey);
                                smap = MergeIdMaps(smap, newIds);
                                int processedCount = Math.Min(newIds.Count, tmpchunk.Count);
                                if (processedCount == 0)
                                    break;
                                pendingSections = [.. pendingSections.Skip(processedCount)];
                            }
                            if (pendingSections.Count > 0)
                            {
                                status = $"{name} {sectionTotal - pendingSections.Count}/{sectionTotal}";
                                entryNum--; //we must have bailed out because of time, so continue to start here.
                            }
                            break;

                        case Tables.Passages:
                            IdMap pmap = GetMap(name, mapKey);
                            while (pmap.Count < lst.Count && DateTime.Now < dtBail)
                            {
                                List<Passage> plst = [];
                                IdMap skippedPassageIds = [];
                                IEnumerable<ResourceObject> tmpchunk = lst.Skip(pmap.Count).Take(DataChunkSize);
                                foreach (ResourceObject ro in tmpchunk)
                                {
                                    Passage psg = ResourceObjectToResource(ro, new Passage(), mapKey);
                                    if (psg.Section != null) //supporting passages won't be imported
                                        plst.Add(psg);
                                    else if (pmap.TryAdd(psg.OfflineId, -1))
                                        skippedPassageIds.TryAdd(psg.OfflineId, -1);
                                }
                                SaveMap(skippedPassageIds, name, mapKey);
                                IdMap newIds = CopyPassages(plst, mapKey, dtBail);
                                SaveMap(newIds, name, mapKey);
                                pmap = MergeIdMaps(pmap, newIds);
                            }
                            if (pmap.Count < lst.Count)
                            {
                                status = $"{name} {pmap.Count}/{lst.Count}";
                                entryNum--; //we must have bailed out because of time, so continue to start here.
                            }
                            break;

                        case Tables.SectionResources:
                            if (sourceProjectSectionIds.Count == 0)
                                sourceProjectSectionIds = GetSourceIdsFromMap(mapKey, Tables.Sections, true);
                            List<ResourceObject> sourceProjectSectionResources = [.. lst.Where(ro =>
                                sourceProjectSectionIds.Contains(GetRelationshipOrAttributeId<Sectionresource>(ro, "section", "section-id", "sectionId"))
                            )];
                            IdMap srmap = GetMap(name, mapKey);
                            int sectionResourceTotal = sourceProjectSectionResources.Count;
                            List<ResourceObject> pendingSectionResources = [.. sourceProjectSectionResources.Where(ro => !srmap.ContainsKey(ro.Id ?? ""))];
                            while (pendingSectionResources.Count > 0 && DateTime.Now < dtBail)
                            {
                                List<ResourceObject> tmpchunk = [.. pendingSectionResources.Take(DataChunkSize)];
                                List<Sectionresource> srlst = [.. tmpchunk
                                    .Select(ro => ResourceObjectToResource(ro, new Sectionresource(), mapKey))];

                                IdMap newIds = CopySectionResources(srlst, orgid, GetSingleId(Tables.Projects, mapKey), dtBail);
                                SaveMap(newIds, name, mapKey);
                                srmap = MergeIdMaps(srmap, newIds);
                                int processedCount = Math.Min(newIds.Count, tmpchunk.Count);
                                if (processedCount == 0)
                                    break;
                                pendingSectionResources = [.. pendingSectionResources.Skip(processedCount)];
                            }
                            if (pendingSectionResources.Count > 0)
                            {
                                status = $"{name} {sectionResourceTotal - pendingSectionResources.Count}/{sectionResourceTotal}";
                                entryNum--; //we must have bailed out because of time, so continue to start here.
                            }
                            break;

                        case Tables.SectionResourceUsers:
                            if (sourceProjectSectionResourceIds.Count == 0)
                                sourceProjectSectionResourceIds = GetSourceIdsFromMap(mapKey, Tables.SectionResources, true);
                            List<Sectionresourceuser> sruLst = [.. lst
                                .Where(ro => sourceProjectSectionResourceIds.Contains(GetRelationshipOrAttributeId<Sectionresourceuser>(ro, "sectionresource", "section-resource-id", "sectionresource-id", "sectionresourceId")))
                                .Select(ro => ResourceObjectToResource(ro, new Sectionresourceuser(), mapKey))
                                .Where(sru => sru.SectionResourceId > 0 && sru.UserId > 0)];
                            CopySectionResourceUsers(sruLst);
                            break;

                        case Tables.Mediafiles:
                            if (plan is null)
                            {
                                int id = GetSingleId(Tables.Plans, mapKey);
                                plan = dbContext.Plans.Find(id);
                            }
                            IdMap mfMap = GetMediafileMap(mapKey);
                            int totalCount = lst.Count;
                            while (mfMap.Count < totalCount && DateTime.Now < dtBail)
                            {
                                int skip = mfMap.Count;
                                //render sources are set in FixEarlyIds once every recording is mapped - here the old id
                                //could only fall back to an unrelated destination row (or nothing) with the same id
                                List<Mediafile> chunk = [.. lst.Skip(skip).Take(MediafileChunkSize)
                                    .Select(ro => ResourceObjectToResource(ro, new Mediafile(), mapKey))];
                                chunk.ForEach(m => { m.RenderSourceMediaId = null; m.RenderSourceMedia = null; });
                                mfMap = await CopyMediafilesAsync(chunk, plan, mapKey, dtBail, archive);
                                if (mfMap.Count == skip)
                                    break; //out of time for the next file - continue in the next request
                            }
                            MediafileMap = mfMap;
                            if (mfMap.Count < totalCount)
                            {
                                status = $"{name} {mfMap.Count}/{lst.Count}";
                                entryNum--; //we must have bailed out because of time, so continue to start here.
                            }
                            break;

                        case Tables.Mediareplacements:
                            if (sourceProjectPassageIds.Count == 0)
                                sourceProjectPassageIds = GetSourceIdsFromMap(mapKey, Tables.Passages, true);
                            List<ResourceObject> sourceProjectMediareplacements = [.. lst.Where(ro =>
                                sourceProjectPassageIds.Contains(GetRelationshipOrAttributeId<Mediareplacement>(ro, "passage", "passage-id", "passageId"))
                            )];
                            IdMap mrmap = GetMap(name, mapKey);
                            int mediareplacementTotal = sourceProjectMediareplacements.Count;
                            List<ResourceObject> pendingMediareplacements = [.. sourceProjectMediareplacements.Where(ro => !mrmap.ContainsKey(ro.Id ?? ""))];
                            while (pendingMediareplacements.Count > 0 && DateTime.Now < dtBail)
                            {
                                List<ResourceObject> tmpchunk = [.. pendingMediareplacements.Take(DataChunkSize)];
                                List<Mediareplacement> mrlst = [];
                                foreach (ResourceObject ro in tmpchunk)
                                {
                                    Mediareplacement mr = ResourceObjectToResource(ro, new Mediareplacement
                                    {
                                        Passage = null!,
                                        ReplacementMediafile = null!
                                    }, mapKey); //with the map key the archive's id isn't kept as the new row's id
                                    //the ids below are the copies - don't let a looked-up navigation override them
                                    mr.Passage = null!;
                                    mr.ReplacementMediafile = null!;
                                    mr.OutputMediafile = null;
                                    string sourcePassageId = GetRelationshipOrAttributeId<Mediareplacement>(ro, "passage", "passage-id", "passageId");
                                    string sourceReplacementMediafileId = GetRelationshipOrAttributeId<Mediareplacement>(ro, "replacement-mediafile", "replacement-mediafile-id", "replacementMediafileId");
                                    string sourceOutputMediafileId = GetRelationshipOrAttributeId<Mediareplacement>(ro, "output-mediafile", "output-mediafile-id", "outputMediafileId");
                                    mr.PassageId = GetCopiedId(Tables.Passages, mapKey, sourcePassageId) ?? 0;
                                    mr.ReplacementMediafileId = GetCopiedId(Tables.Mediafiles, mapKey, sourceReplacementMediafileId) ?? 0;
                                    mr.OutputMediafileId = GetCopiedId(Tables.Mediafiles, mapKey, sourceOutputMediafileId);
                                    mrlst.Add(mr);
                                }
                                IdMap newIds = CopyMediareplacements(mrlst, dtBail);
                                SaveMap(newIds, name, mapKey);
                                mrmap = MergeIdMaps(mrmap, newIds);
                                int processedCount = Math.Min(newIds.Count, tmpchunk.Count);
                                if (processedCount == 0)
                                    break;
                                pendingMediareplacements = [.. pendingMediareplacements.Skip(processedCount)];
                            }
                            if (pendingMediareplacements.Count > 0)
                            {
                                status = $"{name} {mediareplacementTotal - pendingMediareplacements.Count}/{mediareplacementTotal}";
                                entryNum--; //we must have bailed out because of time, so continue to start here.
                            }
                            break;

                        case Tables.Discussions:
                            IdMap dmap = GetMap(name, mapKey);
                            //an unmapped id falls back to the source database's id - never let that reach a group fk
                            HashSet<int> copiedGroups = [.. GetMap(Tables.Groups, mapKey).Values];
                            while (dmap.Count < lst.Count && DateTime.Now < dtBail)
                            {
                                IEnumerable<ResourceObject> tmpchunk = lst.Skip(dmap.Count).Take(DataChunkSize);
                                List<Discussion> dlst = [.. tmpchunk
                                    .Select(ro => ResourceObjectToResource(ro, new Discussion(), mapKey))];
                                foreach (Discussion d in dlst.Where(d => d.GroupId != null && !copiedGroups.Contains(d.GroupId.Value)))
                                {
                                    d.GroupId = null;
                                    d.Group = null;
                                }
                                IdMap newIds = CopyDiscussions(dlst,  dtBail);
                                SaveMap(newIds, name, mapKey);
                                dmap = MergeIdMaps(dmap, newIds);
                            }
                            if (dmap.Count < lst.Count)
                            {
                                status = $"{name} {dmap.Count}/{lst.Count}";
                                entryNum--; //we must have bailed out because of time, so continue to start here.
                            }
                            break;

                        case Tables.Comments:
                            IdMap cmap = GetMap(name, mapKey);
                            while (cmap.Count < lst.Count && DateTime.Now < dtBail)
                            {
                                IEnumerable<ResourceObject> tmpchunk = lst.Skip(cmap.Count).Take(DataChunkSize);
                                List<Comment> clst =[.. tmpchunk
                                    .Select(ro => ResourceObjectToResource(ro, new Comment(), mapKey))];
                                IdMap newIds = CopyComments(clst,  dtBail);
                                SaveMap(newIds, name, mapKey);
                                cmap = MergeIdMaps(cmap, newIds);
                            }
                            if (cmap.Count < lst.Count)
                            {
                                status = $"{name} {cmap.Count}/{lst.Count}";
                                entryNum--; //we must have bailed out because of time, so continue to start here.
                            }
                            break;

                        case Tables.SharedResources:
                            if (sourceProjectPassageIds.Count == 0)
                                sourceProjectPassageIds = GetSourceIdsFromMap(mapKey, Tables.Passages);
                            List<ResourceObject> sourceProjectSharedResources = [.. lst.Where(ro =>
                                sourceProjectPassageIds.Contains(GetRelationshipOrAttributeId<Sharedresource>(ro, "passage", "passage-id", "passageId"))
                            )];
                            IdMap shrmap = GetMap(name, mapKey);
                            int sharedResourceTotal = sourceProjectSharedResources.Count;
                            int noteSharedResourceCount = sourceProjectSharedResources.Count(ro =>
                                ro.Attributes != null
                                && ro.Attributes.TryGetValue("note", out object? rawNote)
                                && rawNote is JsonElement noteElement
                                && noteElement.ValueKind == JsonValueKind.True
                                && noteElement.GetBoolean());
                            Logger.LogInformation("Import shared resources {Count} total, {NoteCount} marked as note/pencil for map {MapKey}", sharedResourceTotal, noteSharedResourceCount, mapKey);
                            List<ResourceObject> pendingSharedResources = [.. sourceProjectSharedResources.Where(ro => !shrmap.ContainsKey(ro.Id ?? ""))];
                            while (pendingSharedResources.Count > 0 && DateTime.Now < dtBail)
                            {
                                List<ResourceObject> tmpchunk = [.. pendingSharedResources.Take(DataChunkSize)];
                                List<Sharedresource> shrlst = [];
                                foreach (ResourceObject ro in tmpchunk)
                                {
                                    Sharedresource sr = ResourceObjectToResource(ro, new Sharedresource(), mapKey);

                                    if (sr.Passage == null) //a shared resource that we didn't import the passage
                                    {
                                        //find an owner
                                        Passage? psg = dbContext.Passages.Where(p => p.OfflineSharedResourceId == ro.Id).FirstOrDefault();
                                        if (psg != null)
                                        {
                                            string psgid = ro.Id?.ToString()??"";
                                            List<Mediafile> media = [.. dbContext.Mediafiles.Where(m => m.OfflinePassageId == psgid)];
                                            media.ForEach(m => m.PassageId = psg.Id);
                                            sr.PassageId = psg.Id;
                                            psg.OfflineSharedResourceId = null;
                                            psg.SharedResourceId = null; //I'm the owner now
                                            List<Mediafile> internalizemedia = [.. dbContext.Mediafiles.Where(m => m.OfflineResourcePassageId == psgid)];
                                            internalizemedia.ForEach(m => m.ResourcePassageId = psg.Id);
                                            dbContext.SaveChanges();
                                            //I may not have imported the artifact category for this shared resource that came from another org
                                            string sourceArtifactCategoryId = GetRelationshipOrAttributeId<Sharedresource>(ro, "artifact-category", "artifact-category-id", "artifactCategoryId");
                                            if (!string.IsNullOrEmpty(sourceArtifactCategoryId) && (sr.ArtifactCategoryId == null || sr.ArtifactCategoryId <= 0))
                                            {
                                                sourceArtifactCategories ??= ReadFileArtifactCategories(archive);
                                                if (sourceArtifactCategories.TryGetValue(sourceArtifactCategoryId, out ResourceObject? categoryRo))
                                                {
                                                    Artifactcategory deferredCategory = ResourceObjectToResource(categoryRo, new Artifactcategory());
                                                    deferredCategory.Id = int.TryParse(sourceArtifactCategoryId, out int parsedCategoryId) ? parsedCategoryId : 0;
                                                    deferredCategory.OfflineId = sourceArtifactCategoryId;
                                                    Artifactcategory? resolvedCategory = ResolveArtifactCategory(deferredCategory, orgid, createIfMissing: true);
                                                    if (resolvedCategory != null)
                                                    {
                                                        sr.ArtifactCategoryId = resolvedCategory.Id;
                                                        SaveId(Tables.ArtifactCategorys, sourceArtifactCategoryId, resolvedCategory.Id, mapKey);
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    shrlst.Add(sr);
                                }
                                IdMap newIds = CopySharedResources(shrlst, shrmap, dtBail);
                                SaveMap(newIds, name, mapKey);
                                shrmap = MergeIdMaps(shrmap, newIds);
                                int processedCount = Math.Min(newIds.Count, tmpchunk.Count);
                                if (processedCount == 0)
                                    break;
                                pendingSharedResources = [.. pendingSharedResources.Skip(processedCount)];
                            }
                            sourceProjectSharedResourceIds = GetSourceIdsFromMap(mapKey, Tables.SharedResources, true);
                            if (pendingSharedResources.Count > 0)
                            {
                                status = $"{name} {sharedResourceTotal - pendingSharedResources.Count}/{sharedResourceTotal}";
                                entryNum--; //we must have bailed out because of time, so continue to start here.
                            }
                            break;

                        case Tables.SharedResourceReferences:
                            if (sourceProjectSharedResourceIds.Count == 0)
                                sourceProjectSharedResourceIds = GetSourceIdsFromMap(mapKey, Tables.SharedResources, true);
                            List<Sharedresourcereference> shrrlst = [.. lst
                                .Where(ro => sourceProjectSharedResourceIds.Contains(GetRelationshipOrAttributeId<Sharedresourcereference>(ro, "shared-resource", "shared-resource-id", "sharedResourceId")))
                                .Select(ro => ResourceObjectToResource(ro, new Sharedresourcereference(), mapKey))
                                .Where(srr => srr.SharedResourceId > 0)];
                            CopySharedResourceReferences(shrrlst);
                            break;

                        case Tables.OrgKeyTerms:
                            List<Orgkeyterm> oktlst = [];
                            foreach (ResourceObject ro in lst)
                                oktlst.Add(ResourceObjectToResource(ro, new Orgkeyterm(), mapKey));
                            SaveMap(CopyOrgKeyTerms(oktlst, orgid), name, mapKey);
                            break;

                        case Tables.OrgKeyTermTargets:
                            List<Orgkeytermtarget> okttlst = [];
                            foreach (ResourceObject ro in lst)
                                okttlst.Add(ResourceObjectToResource(ro, new Orgkeytermtarget(), mapKey));
                            CopyOrgkeytermtargets(okttlst);
                            break;

                        case Tables.OrgKeyTermReferences:
                            List<ResourceObject> sourceProjectOrgKeyTermReferences = [.. lst.Where(ro =>
                                GetRelationshipOrAttributeId<Orgkeytermreference>(ro, "project", "project-id", "projectId") == sourceProjectId
                            )];
                            List<Orgkeytermreference> oktrlst = [..sourceProjectOrgKeyTermReferences.Select(ro => ResourceObjectToResource(ro, new Orgkeytermreference(), mapKey))];
                            CopyOrgkeytermreferences(oktrlst);
                            break;

                        case Tables.Graphics:
                            IdMap gmap = GetMap(name, mapKey);
                            while (gmap.Count < lst.Count && DateTime.Now < dtBail)
                            {
                                IEnumerable<ResourceObject> tmpchunk = lst.Skip(gmap.Count).Take(DataChunkSize);
                                List<Graphic> graphicList =[.. tmpchunk
                                    .Select(ro => ResourceObjectToResource(ro, new Graphic(), mapKey))];
                                gmap = CopyGraphics(graphicList, mapKey, gmap, dtBail);
                            }
                            if (gmap.Count < lst.Count)
                            {
                                status = $"{name} {gmap.Count}/{lst.Count}";
                                entryNum--; //we must have bailed out because of time, so continue to start here.
                            }
                            break;

                        case Tables.OrganizationSchemes:

                            //a bug in export included all schemes.  Limit the list to those for this organization
                            sourceOrgSchemes = [.. lst.Where(ro =>
                                GetRelationshipOrAttributeId<Organizationscheme>(ro, "organization", "organization-id", "organizationId") == sourceOrgId.ToString()
                            )];
                            sourceOrgSchemeIds = [.. sourceOrgSchemes.Select(ro => ro.Id).Where(id => !string.IsNullOrEmpty(id))!];
                            List<Organizationscheme> osList = [.. sourceOrgSchemes.Select(ro => ResourceObjectToResource(ro, new Organizationscheme(), mapKey))];
                            SaveMap(CopyOrgSchemes(osList, orgid), name, mapKey);
                            break;

                        case Tables.OrganizationSchemeSteps:
                            //a bug in export included all schemes.  Limit the list to those for this organization
                            if (sourceOrgSchemes == null)
                            {
                                sourceOrgSchemeIds = [.. dbContext.Copyprojects
                                    .Where(cp => cp.Sourcetable == Tables.OrganizationSchemes && cp.Newprojid == mapKey)
                                    .Select(cp => cp.Oldid)
                                    .Where(id => !string.IsNullOrEmpty(id))!];
                            }
                            List<ResourceObject> sourceOrgSchemeSteps = [.. lst.Where(ro =>
                            {
                                string schemeId = GetRelationshipOrAttributeId<Organizationschemestep>(ro, "organizationscheme", "organizationscheme-id", "organizationschemeId");
                                return sourceOrgSchemeIds.Contains(schemeId);
                            })];
                            IdMap ossMap = GetMap(name, mapKey);
                            int orgSchemeStepTotal = sourceOrgSchemeSteps.Count;
                            List<ResourceObject> pendingOrgSchemeSteps = [.. sourceOrgSchemeSteps.Where(ro => !ossMap.ContainsKey(ro.Id ?? ""))];
                            while (pendingOrgSchemeSteps.Count > 0 && DateTime.Now < dtBail)
                            {
                                List<ResourceObject> sourceOrgSchemeStepsChunk = [.. pendingOrgSchemeSteps.Take(DataChunkSize)];
                                List<Organizationschemestep> ossList = [.. sourceOrgSchemeStepsChunk.Select(ro => ResourceObjectToResource(ro, new Organizationschemestep(), mapKey))];
                                IdMap newids = CopyOrgSchemeSteps(ossList);
                                SaveMap(newids, name, mapKey);
                                ossMap = MergeIdMaps(ossMap, newids);
                                pendingOrgSchemeSteps = [.. pendingOrgSchemeSteps.Skip(sourceOrgSchemeStepsChunk.Count)];
                            }
                            if (pendingOrgSchemeSteps.Count > 0)
                            {
                                status = $"{name} {orgSchemeStepTotal - pendingOrgSchemeSteps.Count}/{orgSchemeStepTotal}";
                                entryNum--; //we must have bailed out because of time, so continue to start here.
                            }
                            break;
                    }
                    //an entry that isn't finished (entryNum was stepped back) must be finished before any later entry -
                    //later tables (discussions, comments...) point at its rows
                    if (entryNum < thisEntry || DateTime.Now >= dtBail)
                    {
                        //Logger.LogCritical("Bailing on import of {n} at entry {e} because time is up. {d}", sourceproject?.Name, entry.FullName, DateTime.Now);
                        complete = false;
                        break;
                    }
                }
                _ = dbContext.SaveChanges();
                string orgName = "";
                string projName = "";
                if (complete)
                {
                    complete = FixEarlyIds(mapKey, dtBail, sameDatabase: false, () => ArchiveRenderSources(archive));
                    orgName =dbContext.Organizations.Find(orgid)?.Name ?? orgid.ToString();
                    if (project is null)
                    {
                        int id = GetSingleId(Tables.Projects, mapKey);
                        project = dbContext.Projects.Find(id);
                    }
                    projName = project?.Name ?? "";
                }

#pragma warning restore CS8604 // Possible null reference argument.

                return new Fileresponse()
                {
                    Id = complete ? orgid : entryNum,
                    Message = complete ? string.Format("{0} {1}", orgName, projName) : status,
                    FileURL = mapKey,
                    Status = complete ? HttpStatusCode.OK : HttpStatusCode.PartialContent,
                    Startindex = complete ? "" : entryNum.ToString(),
                    ContentType = "application/ptf",
                };
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "ImportCopyFile {File} failed in {Name}", sFile, name);
                //a dropped/timed out db connection is worth retrying: 503 tells the client to try the same start again
                //(the batch being saved was rolled back) instead of giving up and cleaning up the import
                return ErrorResponse(name + " " + ExceptionChain(ex), sFile,
                    IsTransient(ex) ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.UnprocessableEntity);
#pragma warning restore CS8604 // Possible null reference argument.
            }
        }
        private static bool IsTransient(Exception ex)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e is Npgsql.NpgsqlException { IsTransient: true } or TimeoutException or IOException
                    || (e is InvalidOperationException && e.Message.Contains("transient failure")))
                    return true;
            }
            return false;
        }
        //every message down to the root cause - the useful one (ex. the postgres error) is often 2-3 levels in
        private static string ExceptionChain(Exception ex)
        {
            List<string> parts = [];
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                string msg = e is Npgsql.PostgresException pg
                    ? $"{pg.SqlState} {pg.MessageText}" + (string.IsNullOrEmpty(pg.TableName) ? "" : $" (table {pg.TableName}{(string.IsNullOrEmpty(pg.ConstraintName) ? "" : ", " + pg.ConstraintName)})")
                    : e is Npgsql.NpgsqlException npg && npg.IsTransient
                        ? $"{e.GetType().Name} (transient): {e.Message}"
                        : e.Message;
                if (!string.IsNullOrEmpty(msg) && !parts.Contains(msg))
                    parts.Add(msg);
            }
            return string.Join("=>", parts);
        }
        //DEPRECATED!!
        private async Task<Fileresponse> ProcessImportDeprecatedCopyFileAsync(
                ZipArchive archive,
                bool neworg,
                string sFile)
        {

            DateTime? sourceDate = CheckSILTranscriber(archive);
            if (sourceDate == null)
                return ErrorResponse("SILTranscriber not present", sFile);

            int orgId = 0;

            //check project
            Project? sourceproject = GetFileProject(archive);
            bool sameOrg = !neworg && sourceproject?.Id > 0;
            if (sameOrg)
            {
                int orgid = sourceproject?.OrganizationId??0;
                Organization? org = dbContext.Organizations.FirstOrDefault(o => o.Id == orgid);
                if (org == null && !neworg)
                {
                    Organization? fileorg = ReadFileOrganization(archive);
                    User currentuser = CurrentUser() ?? new User();
                    string orgName = fileorg?.Name ?? "Unknown";
                    org = dbContext.Organizations.FirstOrDefault(o => o.Name == orgName && o.OwnerId == currentuser.Id && !o.Archived);
                }
                orgId = org?.Id ?? 0;
            }
            //TODO add start and newProjId parameters to allow resuming
            return await ProcessImportCopyFileAsync(archive, orgId, sFile, 0, null);
        }
    }
    #endregion Copy
#pragma warning restore CA1862 // Use the 'StringComparison' method overloads to perform case-insensitive string comparisons

}
