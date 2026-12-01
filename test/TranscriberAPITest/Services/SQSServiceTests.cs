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

    [Fact]
    public async Task SendMessageAsync_SqsRejection_ReturnsError()
    {
        SQSService service = Service(() => Task.FromException<SendMessageResponse>(new AmazonSQSException("Access to the resource is denied")));
        Assert.Equal("error", await service.SendMessageAsync(QueueUrl, "{}", "d", "g"));
    }

    [Fact]
    public void SendMessage_SqsRejectionFromAFaultedTask_ReturnsError()
    {
        // the bug: .Result wrapped this in an AggregateException, so the AmazonSQSException catch never ran
        SQSService service = Service(() => Task.FromException<SendMessageResponse>(new AmazonSQSException("Access to the resource is denied")));
        Assert.Equal("error", service.SendMessage(QueueUrl, "{}", "d", "g"));
    }

    [Fact]
    public async Task SendMessageAsync_UnknownOutcome_Throws()
    {
        // no answer from SQS - the message may have been queued, so it isn't reported as a rejection
        SQSService service = Service(() => Task.FromException<SendMessageResponse>(new TimeoutException("no response")));
        await Assert.ThrowsAsync<TimeoutException>(() => service.SendMessageAsync(QueueUrl, "{}", "d", "g"));
    }
}
