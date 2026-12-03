namespace AiService.Business;

/// <summary>A field-level validation error, surfaced in the API error envelope's details[].</summary>
public record FieldError(string Field, string Message);

/// <summary>
/// Outcome of a business operation. Success carries a value; failure carries a
/// machine code (mapped to an HTTP status by the controller) plus a message and
/// optional field-level details. Keeps controllers thin and HTTP-only.
/// </summary>
public class ServiceResult<T>
{
    public bool Succeeded { get; }
    public T? Value { get; }
    public string? Code { get; }
    public string? Message { get; }
    public IReadOnlyList<FieldError> Errors { get; }

    private ServiceResult(bool ok, T? value, string? code, string? message, IReadOnlyList<FieldError>? errors)
    {
        Succeeded = ok;
        Value = value;
        Code = code;
        Message = message;
        Errors = errors ?? [];
    }

    public static ServiceResult<T> Ok(T value) => new(true, value, null, null, null);

    public static ServiceResult<T> Fail(string code, string message, IReadOnlyList<FieldError>? errors = null) =>
        new(false, default, code, message, errors);
}

/// <summary>Stable error codes mapped to HTTP statuses by the controllers.</summary>
public static class ErrorCodes
{
    public const string Validation = "VALIDATION_ERROR";      // 400
    public const string Unauthorized = "INVALID_CREDENTIALS"; // 401
    public const string Forbidden = "FORBIDDEN";              // 403
    public const string NotFound = "NOT_FOUND";               // 404

    /// <summary>The model call failed or was unavailable — 503, since retrying is reasonable.</summary>
    public const string AiUnavailable = "AI_UNAVAILABLE";     // 503

    /// <summary>Retrieval failed against ingestion-service — 502, an upstream fault.</summary>
    public const string RetrievalFailed = "RETRIEVAL_FAILED";

    /// <summary>The caller is asking faster than their budget allows. Emitted by the rate
    /// limiter middleware, and available here so a service can reach the same status.</summary>
    public const string RateLimited = "RATE_LIMITED"; // 429

    /// <summary>The provider's monthly spend limit is reached — 429 with a Retry-After at the
    /// start of next month. Emitted by the spend limit middleware.</summary>
    public const string AiBudgetExhausted = "AI_BUDGET_EXHAUSTED"; // 429
}
