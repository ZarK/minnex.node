namespace Minnex.Node.Host;

/// <summary>The one error body of the surfaces contract: <c>{ "error": { "code", "message", "hint"? } }</c>.</summary>
public static class NodeErrors
{
    public sealed record ErrorBody(ErrorDetail Error);

    public sealed record ErrorDetail(string Code, string Message, string? Field = null, string? Hint = null);

    public static IResult Result(int status, string code, string message, string? hint = null) =>
        Results.Json(new ErrorBody(new ErrorDetail(code, message, Hint: hint)), NodeJson.Options, statusCode: status);

    public static Task Write(HttpContext context, int status, string code, string message, string? hint = null)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new ErrorBody(new ErrorDetail(code, message, Hint: hint)), NodeJson.Options);
    }
}
