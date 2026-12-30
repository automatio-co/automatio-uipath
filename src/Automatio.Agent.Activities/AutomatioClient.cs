using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Automatio.Agent.Activities;

/// <summary>Calls the Automatio API. A refused call throws an <see cref="AutomatioException"/> that says what fixes it.</summary>
internal sealed class AutomatioClient(string apiKey, HttpMessageHandler? handler = null) : IDisposable
{
    public const string KeysPage = "https://automatio.ai/integrations?tab=api-keys";
    private const string Base = "https://automatio.ai/api/v1";
    private const int Tries = 3;

    // One connection pool for the whole robot process.
    private static readonly SocketsHttpHandler Shared = new() { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
    private readonly HttpClient http = new(handler ?? Shared, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(3) };

    /// <summary>The wait between two tries and between two looks at a task. Tests set it to zero.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Pause { get; init; } = Task.Delay;

    /// <summary>The same idempotency key returns the same task, so a repeat after a network error never starts a second one.</summary>
    public async Task<AgentTask> StartTask(string goal, string? continueTaskId, string idempotencyKey, CancellationToken stop)
    {
        var body = new JsonObject { ["goal"] = goal, ["idempotencyKey"] = idempotencyKey };
        if (!string.IsNullOrWhiteSpace(continueTaskId)) body["conversationId"] = continueTaskId.Trim();
        return AgentTask.From(await Call(HttpMethod.Post, "/agent", body, again: true, stop));
    }

    public async Task<AgentTask> GetTask(string taskId, CancellationToken stop) =>
        AgentTask.From(await Call(HttpMethod.Get, $"/agent/{Uri.EscapeDataString(taskId)}", null, again: true, stop));

    /// <summary>Looks at a task until it no longer runs or the time is up.</summary>
    public async Task<AgentTask> WaitForTask(string taskId, TimeSpan wait, CancellationToken stop)
    {
        var step = TimeSpan.FromSeconds(5);
        for (var waited = TimeSpan.Zero; ; waited += step)
        {
            var task = await GetTask(taskId, stop);
            if (task.Status != "running" || waited + step > wait) return task;
            await Pause(step, stop);
        }
    }

    /// <summary>Stops a task. It is called when the job is being stopped, so it has little time and never throws.</summary>
    public async Task CancelTask(string taskId)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await Call(HttpMethod.Post, $"/agent/{Uri.EscapeDataString(taskId)}/cancel", null, again: false, limit.Token);
        }
        catch (Exception error) when (error is AutomatioException or OperationCanceledException)
        {
            // The task then ends by itself, at the latest at the key's credit limit.
        }
    }

    /// <summary>A search, a page or a picture is not repeated after a server error: the first call may have been done and paid.</summary>
    public async Task<JsonObject> Tool(string name, JsonObject body, CancellationToken stop)
    {
        var answer = await Call(HttpMethod.Post, $"/tools/{name}", body, again: false, stop);
        if (answer["success"]?.GetValueKind() == JsonValueKind.False || answer["data"] is not JsonObject data)
            throw new AutomatioException(0, Text(answer["error"]) is { Length: > 0 } said ? said : "The answer held no data.");
        return data;
    }

    public async Task Download(string url, string path, CancellationToken stop)
    {
        // The picture lies on another host, so the key is not sent along.
        using var answer = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stop);
        if (!answer.IsSuccessStatusCode) throw new AutomatioException((int)answer.StatusCode, "The picture could not be downloaded.");
        await using var file = File.Create(path);
        await answer.Content.CopyToAsync(file, stop);
    }

    private async Task<JsonObject> Call(HttpMethod method, string path, JsonObject? body, bool again, CancellationToken stop)
    {
        for (var attempt = 1; ; attempt++)
        {
            var last = attempt >= Tries;
            using var request = new HttpRequestMessage(method, Base + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            HttpStatusCode status;
            JsonObject answer;
            try
            {
                using var response = await http.SendAsync(request, stop);
                status = response.StatusCode;
                answer = Parse(await response.Content.ReadAsStringAsync(stop));
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
            {
                if (last || !again) throw new AutomatioException(0, $"Could not reach Automatio: {error.Message}", error);
                await Pause(TimeSpan.FromSeconds(attempt), stop);
                continue;
            }
            if ((int)status is >= 200 and < 300) return answer;
            if (!last && (status == HttpStatusCode.TooManyRequests || (again && (int)status >= 500)))
            {
                await Pause(TimeSpan.FromSeconds(2 * attempt), stop);
                continue;
            }
            throw new AutomatioException((int)status, Refusal((int)status, answer));
        }
    }

    private static string Refusal(int status, JsonObject answer)
    {
        var said = Text(answer["error"]);
        if (said.Length == 0)
            said = status switch
            {
                400 => "A field has a value it cannot use.",
                401 => $"The API key is wrong or was deleted. Create one at {KeysPage}",
                402 => "No credits are left, or the key has reached its limit. See https://automatio.ai/pricing and the key's limit.",
                403 => $"This key may not do that. Tick \"Agent runs\" for tasks and \"Data tools\" for the other activities at {KeysPage}",
                404 => "No task with this ID belongs to the key.",
                429 => "Too many calls in a short time, or the key has reached its limit for today.",
                _ => "The call failed on Automatio's side. Try again later.",
            };
        var remedy = answer["remedy"] as JsonObject;
        return string.Join(' ', new[] { said, Text(remedy?["action"]), Text(remedy?["url"]) }.Where(part => part.Length > 0));
    }

    private static JsonObject Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static string Text(JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>().Trim() : "";

    public void Dispose() => http.Dispose();
}

internal sealed record AgentTask(string Id, string Status, string Answer, string StoppedEarly, double CreditsSpent, bool Withheld)
{
    public static AgentTask From(JsonObject task) => new(
        AutomatioClient.Text(task["jobId"]),
        AutomatioClient.Text(task["status"]),
        AutomatioClient.Text(task["result"]),
        AutomatioClient.Text(task["stoppedEarly"]),
        task["creditsSpent"]?.GetValueKind() == JsonValueKind.Number ? task["creditsSpent"]!.GetValue<double>() : 0,
        AutomatioClient.Text(task["resultWithheld"]).Length > 0);

    /// <summary>A task without an answer to use stops the workflow, or a later step would work with an empty text.</summary>
    public AgentTask OrThrow()
    {
        var page = $"See https://automatio.ai/chat/{Uri.EscapeDataString(Id)}";
        if (Status is "failed" or "cancelled") throw new AutomatioException(0, $"The task {(Status == "failed" ? "failed" : "was cancelled")}. {Answer} {page}".Replace("  ", " "));
        if (Withheld) throw new AutomatioException(0, $"The answer is shown in Automatio only, because the task may have used your Google data. {page}");
        return this;
    }
}

/// <summary>Automatio refused a call, or a task failed. The message says why and what fixes it.</summary>
public sealed class AutomatioException : Exception
{
    /// <summary>The HTTP status of the refusal, or 0 when there was no answer.</summary>
    public int StatusCode { get; }

    /// <summary>Makes the exception.</summary>
    public AutomatioException(int statusCode, string message, Exception? inner = null) : base(message, inner) => StatusCode = statusCode;
}
