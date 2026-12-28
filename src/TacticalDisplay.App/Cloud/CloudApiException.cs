using System.Net;

namespace TacticalDisplay.App.Cloud;

public sealed class CloudApiException : Exception
{
    public CloudApiException(string message, HttpStatusCode? statusCode = null, string? errorCode = null, bool isNetworkError = false, Exception? inner = null)
        : base(message, inner) { StatusCode = statusCode; ErrorCode = errorCode; IsNetworkError = isNetworkError; }
    public HttpStatusCode? StatusCode { get; }
    public string? ErrorCode { get; }
    /// <summary>The answer of VTSD Cloud itself. A 401 without its code can come from a network in between.</summary>
    public bool IsSessionRejected => IsUnauthorized && ErrorCode == "UNAUTHORIZED";
    public bool IsUnauthorized => StatusCode == HttpStatusCode.Unauthorized;
    public bool IsRateLimited => StatusCode == HttpStatusCode.TooManyRequests;
    public bool IsNetworkError { get; }
    /// <summary>The same request can succeed later without any change by the user.</summary>
    public bool IsTransient => IsNetworkError || IsRateLimited || (int?)StatusCode >= 500;
}
