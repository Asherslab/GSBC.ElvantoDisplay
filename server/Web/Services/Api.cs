using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GSBC.ElvantoDisplay.Contracts;

namespace GSBC.ElvantoDisplay.Web.Services;

/// <summary>An answer from the server: the value, or the problem to show in words.</summary>
public sealed record Result<T>(T? Value, string? Problem, HttpStatusCode Status)
{
    public bool Ok => Problem is null;
}

/// <summary>
/// The server's JSON API, from the same origin (the session cookie rides along). Every failure comes back as words a person
/// can act on, never an exception: the server's own <see cref="Contracts.Problem"/> message when it sent one.
/// </summary>
public sealed class Api(HttpClient http)
{
    public const string Offline = "Can't reach the server. Check the connection and try again.";

    /// <summary>Raised on any 401: the session ended (signed out elsewhere, removed, or expired).</summary>
    public event Action? SignedOut;

    public Task<Result<T>> GetAsync<T>(string path) => Send<T>(() => http.GetAsync(path));

    public Task<Result<T>> PostAsync<T>(string path, object body) => Send<T>(() => http.PostAsJsonAsync(path, body));

    public Task<Result<T>> PutAsync<T>(string path, object body) => Send<T>(() => http.PutAsJsonAsync(path, body));

    public Task<Result<T>> DeleteAsync<T>(string path) => Send<T>(() => http.DeleteAsync(path));

    public async Task<Result<bool>> PostAsync(string path, object body)
    {
        Result<JsonElement?> r = await Send<JsonElement?>(() => http.PostAsJsonAsync(path, body), allowEmpty: true);
        return new Result<bool>(r.Ok, r.Problem, r.Status);
    }

    /// <summary>Uploads one file as multipart form data, in the field "file".</summary>
    public Task<Result<T>> PostFileAsync<T>(string path, Stream stream, string name, string contentType) => Send<T>(() =>
    {
        var part = new StreamContent(stream);
        part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        var content = new MultipartFormDataContent { { part, "file", name } };
        return http.PostAsync(path, content);
    });

    /// <summary>A POST whose answer is raw JSON text (WebAuthn options), passed to the browser untouched.</summary>
    public async Task<Result<string>> PostForTextAsync(string path, object body)
    {
        try
        {
            using HttpResponseMessage response = await http.PostAsJsonAsync(path, body);
            if (response.IsSuccessStatusCode)
                return new Result<string>(await response.Content.ReadAsStringAsync(), null, response.StatusCode);
            return new Result<string>(null, await ProblemOf(response), response.StatusCode);
        }
        catch (HttpRequestException)
        {
            return new Result<string>(null, Offline, 0);
        }
    }

    private async Task<Result<T>> Send<T>(Func<Task<HttpResponseMessage>> send, bool allowEmpty = false)
    {
        try
        {
            using HttpResponseMessage response = await send();
            if (response.IsSuccessStatusCode)
            {
                if (allowEmpty && response.Content.Headers.ContentLength is 0 or null && response.Content.Headers.ContentType is null)
                    return new Result<T>(default, null, response.StatusCode);
                return new Result<T>(await response.Content.ReadFromJsonAsync<T>(), null, response.StatusCode);
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                SignedOut?.Invoke();
            return new Result<T>(default, await ProblemOf(response), response.StatusCode);
        }
        catch (HttpRequestException)
        {
            return new Result<T>(default, Offline, 0);
        }
        catch (JsonException)
        {
            return new Result<T>(default, "The server sent something this page doesn't understand. Reload the page.", 0);
        }
    }

    private static async Task<string> ProblemOf(HttpResponseMessage response)
    {
        try
        {
            if (response.Content.Headers.ContentType?.MediaType == "application/json"
                && await response.Content.ReadFromJsonAsync<Problem>() is { Message.Length: > 0 } problem)
                return problem.Message;
        }
        catch (JsonException) { }
        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "You're signed out. Sign in again.",
            HttpStatusCode.Forbidden => "You don't have permission to do that.",
            HttpStatusCode.NotFound => "That isn't there any more. Reload the page.",
            HttpStatusCode.TooManyRequests => "Too many tries in a minute. Wait a moment and try again.",
            _ => $"The server couldn't do that ({(int)response.StatusCode}). Try again.",
        };
    }
}
