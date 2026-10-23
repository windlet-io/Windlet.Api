using System.Net;

namespace Services;

public class InvalidPayloadException : Exception
{
    public int StatusCode { get; } = (int)HttpStatusCode.BadRequest;
    public object? Details { get; }

    public InvalidPayloadException(string message, object? details = null) : base(message)
    {
        Details = details;
    }
}
