using JsonApiDotNetCore.Errors;
using JsonApiDotNetCore.Serialization.Objects;
using System.Net;

namespace SIL.Transcriber.Utility;

//a linked recording (content type .../s3link) whose url the server won't fetch - online it's a 422
public class LinkNotAllowedException(string url, string reason) : JsonApiException(new ErrorObject(HttpStatusCode.UnprocessableEntity)
{
    Title = "Recording link not allowed",
    Detail = $"The recording at {url} can't be fetched: {reason}."
})
{
    public string Url { get; } = url;
    public string Reason { get; } = reason;
}
