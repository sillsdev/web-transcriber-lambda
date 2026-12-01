using Amazon.SQS;
using Amazon.SQS.Model;
using Newtonsoft.Json;
using SIL.Transcriber.Services.Contracts;
using static SIL.Transcriber.Utility.EnvironmentHelpers;

namespace SIL.Transcriber.Services
{
    public class SQSBibleBrainGeneralResourceMessageBody
    {
        public string Type { get; } = "general";
        public string FilesetId { get; set; } = "";
        public string? Codec { get; set; }  //mp3, opus
        public string Book { get; set; } = "";
        public int Chapter { get; set; }
        public int PlanId { get; set; }
        public string Lang { get; set; } = "";
        public string Desc { get; set; } = "";
        public int ArtifactTypeId { get; set; }
        public int? ArtifactCategoryId { get; set; }
        public string Token { get; set; } = "";
    }

    public class SQSBibleBrainResourceMessageBody
    {
        public string Type { get; } = "resource";
        public string FilesetId { get; set; } = "";
        public string Book { get; set; } = "";
        public int Chapter { get; set; }
        public int? PassageId { get; set; }
        public int SectionId { get; set; }
        public int PlanId { get; set; }
        public string Lang { get; set; } = "";
        public string Desc { get; set; } = "";
        public int Startverse { get; set; }
        public int Endverse { get; set; }
        public int Sequence { get; set; }
        public int ArtifactTypeId { get; set; }
        public int? ArtifactCategoryId { get; set; }
        public int OrgWorkflowStepId { get; set; }
        public string Token { get; set; } = "";
    }

    public class SQSExportMessageBody
    {
        public string Folder { get; set; } = "";
        public string PTFFile { get; set; } = "";
        public int ProjectId { get; set; }
        public int Start { get; set; }
    }
    public class SQSService(IAmazonSQS client, ILoggerFactory loggerFactory) : ISQSService
    {
        private readonly IAmazonSQS _client = client;
        protected ILogger<SQSService> Logger { get; set; } = loggerFactory.CreateLogger<SQSService>();

        public async Task<int> MessageCount(string queue)
        {
            GetQueueAttributesResponse attributes = await _client.GetQueueAttributesAsync(new
                GetQueueAttributesRequest
            {
                QueueUrl = queue,
                AttributeNames = ["ApproximateNumberOfMessages"]
            });

            return attributes.Attributes?.TryGetValue("ApproximateNumberOfMessages", out string? messageCount) == true
                ? int.TryParse(messageCount, out int count) ? count : 0
                : throw new Exception("Couldn't retrieve message count");
        }
        public async Task<int> BBMessageCount()
        {
            string queue = GetVarOrThrow("SIL_TR_BIBLEBRAIN_QUEUE");
            return await MessageCount(queue);
        }


        public string SendBBResourceMessage(string filesetId,
                                            string book,
                                            int chapter,
                                            int? psgId,
                                            int sectionId,
                                            int planId,
                                            string lang,
                                            string desc,
                                            int startverse,
                                            int endverse,
                                            int seq,
                                            int artifactTypeId,
                                            int? artifactCategoryId,
                                            int orgWorkflowStepId,
                                            string token)
        {
            SQSBibleBrainResourceMessageBody body = new()
            {
                FilesetId= filesetId,
                Book= book,
                Chapter= chapter,
                PassageId= psgId,
                SectionId= sectionId,
                PlanId= planId,
                Lang= lang,
                Desc= desc,
                Startverse= startverse,
                Endverse= endverse,
                Sequence= seq,
                ArtifactTypeId= artifactTypeId,
                ArtifactCategoryId = artifactCategoryId,
                OrgWorkflowStepId= orgWorkflowStepId,
                Token = token
            };
            string url = GetVarOrThrow("SIL_TR_BIBLEBRAIN_QUEUE");
            string msg = JsonConvert.SerializeObject(body);
            return SendMessage(url, msg, $"{filesetId}{sectionId}{psgId ?? 0}", filesetId.ToString());
        }
        public string SendBBGeneralMessage(string filesetId,
                                   string? codec,
                                   string book,
                                   int chapter,
                                   int planId,
                                   string lang,
                                   string desc,
                                   int artifactTypeId,
                                   int? artifactCategoryId,
                                   string token)
        {
            SQSBibleBrainGeneralResourceMessageBody body = new()
            {
                FilesetId= filesetId,
                Codec= codec,
                Book= book,
                Chapter= chapter,
                PlanId= planId,
                Lang= lang,
                Desc= desc,
                ArtifactTypeId= artifactTypeId,
                ArtifactCategoryId = artifactCategoryId,
                Token = token
            };
            string url = GetVarOrThrow("SIL_TR_BIBLEBRAIN_QUEUE");
            string msg = JsonConvert.SerializeObject(body);
            return SendMessage(url, msg, $"{filesetId}_gr", filesetId.ToString());
        }
        public string SendExportMessage(int projectId, string folder, string ptfFile, int start)
        {
            SQSExportMessageBody body = new()
            {
                PTFFile = ptfFile,
                Start = start,
                ProjectId = projectId,
                Folder = folder
            };
            string url = GetVarOrDefault("SIL_TR_EXPORT_QUEUE", "https://sqs.us-east-1.amazonaws.com/620141372223/APMExportQueue-dev.fifo");

            return SendMessage(url, JsonConvert.SerializeObject(body), $"{projectId}_{start}_{DateTime.Now.Millisecond}", projectId.ToString());
        }
        // Allow the caller to provide either a full queue URL, a queue name, or an ARN.
        // Resolve to a full QueueUrl when needed so the AmazonSQS client always gets a valid URI.
        public string ResolveQueueUrl(string url) => ResolveQueueUrlAsync(url).GetAwaiter().GetResult();
        public async Task<string> ResolveQueueUrlAsync(string url)
        {
            string finalQueueUrl = url ?? string.Empty;
            if (!finalQueueUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                // If an ARN was provided (arn:aws:sqs:region:acct:queue-name) or a path-like value,
                // extract the queue name (the last segment) and resolve the URL from SQS.
                string queueName = finalQueueUrl;
                if (queueName.StartsWith("arn:", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = queueName.Split(':');
                    if (parts.Length > 0)
                        queueName = parts[^1];
                }
                if (queueName.Contains('/'))
                {
                    string[] segs = queueName.Split('/');
                    queueName = segs[^1];
                }

                GetQueueUrlResponse getQueueUrlResp = await _client.GetQueueUrlAsync(new GetQueueUrlRequest { QueueName = queueName });
                finalQueueUrl = getQueueUrlResp.QueueUrl;
            }
            return finalQueueUrl;
        }
        public string SendMessage(string url, string body, string? deDup, string? groupId) =>
            SendMessageAsync(url, body, deDup, groupId).GetAwaiter().GetResult();
        // Returns the message id, or "error" when SQS definitely rejected the message (it answered with an error,
        // e.g. access denied or no such queue). Anything else - a timeout, a dropped connection - is thrown, since
        // the message may or may not have been queued.
        // (Awaited rather than .Result, which wrapped the SQS error in an AggregateException this catch never saw.)
        public async Task<string> SendMessageAsync(string url, string body, string? deDup, string? groupId)
        {
            try
            {
                string finalQueueUrl = await ResolveQueueUrlAsync(url);

                SendMessageRequest sendMessageRequest = new ()
                {
                    QueueUrl = finalQueueUrl,
                    MessageBody = body,
                    MessageGroupId = groupId,
                };
                if (finalQueueUrl.EndsWith("fifo", StringComparison.OrdinalIgnoreCase))
                    sendMessageRequest.MessageDeduplicationId = string.Concat(deDup ?? "", Guid.NewGuid().ToString());

                //Logger.LogCritical("***** body {m} groupId {g} deDup {d}", sendMessageRequest.MessageBody, sendMessageRequest.MessageGroupId, sendMessageRequest.MessageDeduplicationId);
                SendMessageResponse sqsSend = await _client.SendMessageAsync(sendMessageRequest);
                return sqsSend.MessageId;
            }
            catch (AmazonSQSException ex)
            {
                Logger.LogError("SendMessageError {e} {m}", ex.Message, ex.InnerException?.Message);
                return "error";
            }
        }

    }
}
