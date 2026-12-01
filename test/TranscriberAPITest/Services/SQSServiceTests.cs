using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SIL.Transcriber.Services;
using Xunit;

namespace TranscriberAPI.Tests.Services;

public class SQSServiceTests
{
    private const string QueueUrl = "https://sqs.example/APMPublishQueue-test.fifo";

    private static SQSService Service(Func<Task<SendMessageResponse>> send)
    {
        Mock<IAmazonSQS> client = new();
        client.Setup(c => c.SendMessageAsync(It.IsAny<SendMessageRequest>(), It.IsAny<CancellationToken>()))
            .Returns(send);
        return new SQSService(client.Object, NullLoggerFactory.Instance);
    }

    [Fact]
    public async Task SendMessageAsync_ReturnsTheMessageId()
    {
        SQSService service = Service(() => Task.FromResult(new SendMessageResponse { MessageId = "m-1" }));
        Assert.Equal("m-1", await service.SendMessageAsync(QueueUrl, "{}", "d", "g"));
    }

    private static AmazonSQSException SqsError(System.Net.HttpStatusCode status, string code, string message) =>
        new(message, (int)status >= 500 ? Amazon.Runtime.ErrorType.Receiver : Amazon.Runtime.ErrorType.Sender, code, "request-id", status);

    // a 4xx answer means SQS didn't carry out the request
    [Theory]
    [InlineData(System.Net.HttpStatusCode.Forbidden, "AccessDenied")]
    [InlineData(System.Net.HttpStatusCode.BadRequest, "AWS.SimpleQueueService.NonExistentQueue")]
    [InlineData(System.Net.HttpStatusCode.BadRequest, "RequestThrottled")]
    public async Task SendMessageAsync_DefiniteRejection_ReturnsError(System.Net.HttpStatusCode status, string code)
    {
        SQSService service = Service(() => Task.FromException<SendMessageResponse>(SqsError(status, code, "rejected")));
        Assert.Equal("error", await service.SendMessageAsync(QueueUrl, "{}", "d", "g"));
    }

    // a 5xx is SQS's own failure, which can come after it stored the message - the outcome is unknown
    [Theory]
    [InlineData(System.Net.HttpStatusCode.InternalServerError, "InternalError")]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable, "ServiceUnavailable")]
    public async Task SendMessageAsync_ServerError_IsAnUnknownOutcome(System.Net.HttpStatusCode status, string code)
    {
        SQSService service = Service(() => Task.FromException<SendMessageResponse>(SqsError(status, code, "server error")));
        AmazonSQSException ex = await Assert.ThrowsAsync<AmazonSQSException>(() => service.SendMessageAsync(QueueUrl, "{}", "d", "g"));
        Assert.Equal(status, ex.StatusCode);
    }

    [Fact]
    public async Task SendMessageAsync_ErrorWithoutAStatus_IsAnUnknownOutcome()
    {
        SQSService service = Service(() => Task.FromException<SendMessageResponse>(new AmazonSQSException("no status")));
        await Assert.ThrowsAsync<AmazonSQSException>(() => service.SendMessageAsync(QueueUrl, "{}", "d", "g"));
    }

    [Fact]
    public void SendMessage_SqsRejection_Throws()
    {
        // sync callers (exports, BibleBrain) don't check a result - a rejection must not look like a queued job.
        // It's the AWS exception itself, not an AggregateException wrapping it.
        SQSService service = Service(() => Task.FromException<SendMessageResponse>(new AmazonSQSException("Access to the resource is denied")));
        AmazonSQSException ex = Assert.Throws<AmazonSQSException>(() => service.SendMessage(QueueUrl, "{}", "d", "g"));
        Assert.Equal("Access to the resource is denied", ex.Message);
    }

    [Fact]
    public void SendExportMessage_SqsRejection_Throws()
    {
        Environment.SetEnvironmentVariable("SIL_TR_EXPORT_QUEUE", QueueUrl);
        SQSService service = Service(() => Task.FromException<SendMessageResponse>(new AmazonSQSException("Access to the resource is denied")));
        Assert.Throws<AmazonSQSException>(() => service.SendExportMessage(1, "exports", "project.ptf", 0));
    }

    [Fact]
    public void SendBBResourceMessage_SqsRejection_Throws()
    {
        Environment.SetEnvironmentVariable("SIL_TR_BIBLEBRAIN_QUEUE", QueueUrl);
        SQSService service = Service(() => Task.FromException<SendMessageResponse>(new AmazonSQSException("Access to the resource is denied")));
        Assert.Throws<AmazonSQSException>(() => service.SendBBResourceMessage("ENGESV", "GEN", 1, null, 1, 1, "eng", "desc", 1, 3, 1, 1, null, 1, "token"));
    }

    [Fact]
    public void SendMessage_ReturnsTheMessageId()
    {
        SQSService service = Service(() => Task.FromResult(new SendMessageResponse { MessageId = "m-2" }));
        Assert.Equal("m-2", service.SendMessage(QueueUrl, "{}", "d", "g"));
    }

    [Fact]
    public async Task SendMessageAsync_UnknownOutcome_Throws()
    {
        // no answer from SQS - the message may have been queued, so it isn't reported as a rejection
        SQSService service = Service(() => Task.FromException<SendMessageResponse>(new TimeoutException("no response")));
        await Assert.ThrowsAsync<TimeoutException>(() => service.SendMessageAsync(QueueUrl, "{}", "d", "g"));
    }
}
