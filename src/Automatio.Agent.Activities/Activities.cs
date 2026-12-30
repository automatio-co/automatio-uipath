using System.Activities;
using System.Data;
using System.Net;
using System.Security;
using System.Text.Json.Nodes;

namespace Automatio.Agent.Activities;

/// <summary>What every Automatio activity shares: the API key, and a call that a stopped job cancels.</summary>
public abstract class AutomatioActivity : AsyncCodeActivity
{
    /// <summary>The API key, for example from a credential asset in Orchestrator.</summary>
    [RequiredArgument]
    public InArgument<SecureString>? ApiKey { get; set; }

    /// <summary>Lets a test put its own answers in place of the network.</summary>
    internal static Func<string, AutomatioClient> Connect { get; set; } = key => new AutomatioClient(key);

    /// <summary>
    /// Reads the inputs before the first await and returns the call. What the call returns sets the outputs, because
    /// the workflow lets an activity touch its arguments only at the start and at the end.
    /// </summary>
    private protected abstract Task<Action<ActivityContext>> Run(ActivityContext context, CancellationToken stop);

    /// <inheritdoc />
    protected sealed override IAsyncResult BeginExecute(AsyncCodeActivityContext context, AsyncCallback callback, object state)
    {
        var stop = new CancellationTokenSource();
        var work = Run(context, stop.Token);
        context.UserState = (stop, work);
        var ended = new TaskCompletionSource(state, TaskCreationOptions.RunContinuationsAsynchronously);
        work.ContinueWith(_ =>
        {
            ended.SetResult();
            callback?.Invoke(ended.Task);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return ended.Task;
    }

    /// <inheritdoc />
    protected sealed override void EndExecute(AsyncCodeActivityContext context, IAsyncResult result)
    {
        var (stop, work) = ((CancellationTokenSource, Task<Action<ActivityContext>>))context.UserState;
        using (stop)
        {
            if (work.IsCanceled && context.IsCancellationRequested) context.MarkCanceled();
            // GetAwaiter throws the error itself. Result would hide it inside an AggregateException.
            else work.GetAwaiter().GetResult()(context);
        }
    }

    /// <inheritdoc />
    protected sealed override void Cancel(AsyncCodeActivityContext context) =>
        (((CancellationTokenSource, Task<Action<ActivityContext>>))context.UserState).Item1.Cancel();

    private protected AutomatioClient Client(ActivityContext context)
    {
        var key = new NetworkCredential("", ApiKey?.Get(context)).Password.Trim();
        if (key.Length == 0) throw new ArgumentException($"API Key is empty. Create a key at {AutomatioClient.KeysPage}");
        return Connect(key);
    }

    private protected static string Need(InArgument<string>? argument, ActivityContext context, string name)
    {
        var value = argument?.Get(context)?.Trim();
        return string.IsNullOrEmpty(value) ? throw new ArgumentException($"{name} is empty.") : value;
    }
}

/// <summary>What the two activities for tasks have in common: the outputs.</summary>
public abstract class AgentTaskActivity : AutomatioActivity
{
    /// <summary>The agent's answer. Empty while the task has not ended.</summary>
    public OutArgument<string>? Answer { get; set; }

    /// <summary>running, awaiting_input or completed.</summary>
    public OutArgument<string>? Status { get; set; }

    /// <summary>Why a completed task ended before the agent was done, for example credit_limit. Empty when it ended by itself.</summary>
    public OutArgument<string>? StoppedEarly { get; set; }

    /// <summary>The credits the task has spent so far.</summary>
    public OutArgument<double>? CreditsSpent { get; set; }

    private protected void Hand(ActivityContext context, AgentTask task)
    {
        Answer?.Set(context, task.Answer);
        Status?.Set(context, task.Status);
        StoppedEarly?.Set(context, task.StoppedEarly);
        CreditsSpent?.Set(context, task.CreditsSpent);
    }
}

/// <summary>Gives an agent a goal in plain words and waits for the answer.</summary>
public sealed class RunAgentTask : AgentTaskActivity
{
    /// <summary>What the agent should do, in plain words. It sees only this text.</summary>
    [RequiredArgument]
    public InArgument<string>? Goal { get; set; }

    /// <summary>How long to wait for the answer. A task that takes longer goes on running.</summary>
    public InArgument<int> MaxWaitMinutes { get; set; } = 10;

    /// <summary>The ID of an earlier task, to go on from it.</summary>
    public InArgument<string>? ContinueTaskId { get; set; }

    /// <summary>The same reference with the same goal never starts a second task, for example the ID of a queue item.</summary>
    public InArgument<string>? Reference { get; set; }

    /// <summary>The ID of the task, for Get Agent Task.</summary>
    public OutArgument<string>? TaskId { get; set; }

    private protected override async Task<Action<ActivityContext>> Run(ActivityContext context, CancellationToken stop)
    {
        var goal = Need(Goal, context, "Goal");
        var wait = TimeSpan.FromMinutes(Math.Max(0, MaxWaitMinutes.Get(context)));
        var earlier = ContinueTaskId?.Get(context);
        var reference = Reference?.Get(context)?.Trim();
        using var client = Client(context);
        var task = await client.StartTask(goal, earlier, $"uipath-{(string.IsNullOrEmpty(reference) ? Guid.NewGuid().ToString("N") : reference)}", stop);
        try
        {
            task = await client.WaitForTask(task.Id, wait, stop);
        }
        catch (OperationCanceledException)
        {
            // The job was stopped, so nobody waits for the answer any more: stop the spending too.
            await client.CancelTask(task.Id);
            throw;
        }
        return done =>
        {
            TaskId?.Set(done, task.Id);
            Hand(done, task.OrThrow());
        };
    }
}

/// <summary>Reads the status and the answer of a task that was started earlier.</summary>
public sealed class GetAgentTask : AgentTaskActivity
{
    /// <summary>The Task ID that Run Agent Task returned.</summary>
    [RequiredArgument]
    public InArgument<string>? TaskId { get; set; }

    /// <summary>How long to wait when the task still runs. 0 looks once.</summary>
    public InArgument<int> MaxWaitMinutes { get; set; } = 0;

    private protected override async Task<Action<ActivityContext>> Run(ActivityContext context, CancellationToken stop)
    {
        var id = Need(TaskId, context, "Task ID");
        var wait = TimeSpan.FromMinutes(Math.Max(0, MaxWaitMinutes.Get(context)));
        using var client = Client(context);
        var task = await client.WaitForTask(id, wait, stop);
        return done => Hand(done, task.OrThrow());
    }
}

/// <summary>Searches the web and returns the results as a table.</summary>
public sealed class SearchWeb : AutomatioActivity
{
    /// <summary>What to search for.</summary>
    [RequiredArgument]
    public InArgument<string>? Query { get; set; }

    /// <summary>Two letters, for local results.</summary>
    public InArgument<string>? Country { get; set; }

    /// <summary>One row for each result, with the columns Title, Url, Description and Date.</summary>
    public OutArgument<DataTable>? Results { get; set; }

    private protected override async Task<Action<ActivityContext>> Run(ActivityContext context, CancellationToken stop)
    {
        var body = new JsonObject { ["query"] = Need(Query, context, "Query") };
        if (Country?.Get(context)?.Trim() is { Length: > 0 } country) body["country"] = country.ToLowerInvariant();
        using var client = Client(context);
        var data = await client.Tool("web_search", body, stop);
        var table = new DataTable("Results");
        foreach (var column in new[] { "Title", "Url", "Description", "Date" }) table.Columns.Add(column, typeof(string));
        foreach (var row in (data["results"] as JsonArray ?? []).OfType<JsonObject>())
            table.Rows.Add(AutomatioClient.Text(row["title"]), AutomatioClient.Text(row["url"]), AutomatioClient.Text(row["description"]), AutomatioClient.Text(row["date"]));
        return done => Results?.Set(done, table);
    }
}

/// <summary>Reads the main text of a public web page as Markdown.</summary>
public sealed class ReadWebPage : AutomatioActivity
{
    /// <summary>The address of the page.</summary>
    [RequiredArgument]
    public InArgument<string>? Url { get; set; }

    /// <summary>The main text of the page, as Markdown.</summary>
    public OutArgument<string>? Content { get; set; }

    /// <summary>The title of the page.</summary>
    public OutArgument<string>? Title { get; set; }

    private protected override async Task<Action<ActivityContext>> Run(ActivityContext context, CancellationToken stop)
    {
        var body = new JsonObject { ["url"] = Need(Url, context, "Page Address") };
        using var client = Client(context);
        var data = await client.Tool("web_read_url", body, stop);
        return done =>
        {
            Content?.Set(done, AutomatioClient.Text(data["content"]));
            Title?.Set(done, AutomatioClient.Text(data["title"]));
        };
    }
}

/// <summary>Takes a picture of a public web page.</summary>
public sealed class TakeWebScreenshot : AutomatioActivity
{
    /// <summary>The address of the page.</summary>
    [RequiredArgument]
    public InArgument<string>? Url { get; set; }

    /// <summary>The whole page instead of its first screen.</summary>
    public InArgument<bool> FullPage { get; set; } = false;

    /// <summary>Where to save the picture, for example page.png. Empty saves no file.</summary>
    public InArgument<string>? SaveAs { get; set; }

    /// <summary>A link to the picture. It works for a limited time.</summary>
    public OutArgument<string>? ScreenshotUrl { get; set; }

    /// <summary>The full path of the saved picture. Empty when no file was saved.</summary>
    public OutArgument<string>? SavedPath { get; set; }

    private protected override async Task<Action<ActivityContext>> Run(ActivityContext context, CancellationToken stop)
    {
        var body = new JsonObject { ["url"] = Need(Url, context, "Page Address"), ["fullPage"] = FullPage.Get(context) };
        var path = SaveAs?.Get(context)?.Trim() is { Length: > 0 } wanted ? Path.GetFullPath(wanted) : "";
        using var client = Client(context);
        var data = await client.Tool("web_screenshot", body, stop);
        var picture = AutomatioClient.Text(data["screenshotUrl"]);
        if (path.Length > 0) await client.Download(picture, path, stop);
        return done =>
        {
            ScreenshotUrl?.Set(done, picture);
            SavedPath?.Set(done, path);
        };
    }
}
