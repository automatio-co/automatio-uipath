using System.Activities;
using System.Activities.DesignViewModels;
using System.Data;
using System.Net;
using System.Reflection;
using System.Resources;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;
using Automatio.Agent.Activities;
using Automatio.Agent.Activities.ViewModels;
using Xunit;

// The activities reach the network through one static door, so the tests take turns.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Automatio.Agent.Tests;

public class ActivityTests
{
    private readonly List<(string Call, string Body, string Key)> calls = [];

    private sealed class Net(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(stop);
            stop.ThrowIfCancellationRequested();
            return answer(request, body);
        }
    }

    private void Answers(params (int Status, string Body)[] answers)
    {
        var next = 0;
        Use((_, _) => answers[Math.Min(next++, answers.Length - 1)], (_, _) => Task.CompletedTask);
    }

    private void Use(Func<HttpRequestMessage, string, (int Status, string Body)> answer, Func<TimeSpan, CancellationToken, Task> pause) =>
        AutomatioActivity.Connect = key => new AutomatioClient(key, new Net((request, body) =>
        {
            calls.Add(($"{request.Method} {request.RequestUri}", body, request.Headers.Authorization?.ToString() ?? ""));
            var (status, text) = answer(request, body);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        })) { Pause = pause };

    private static T WithKey<T>(T activity, string key = "made-up-key") where T : AutomatioActivity
    {
        var secret = new NetworkCredential("", key).SecurePassword;
        activity.ApiKey = new InArgument<SecureString>(_ => secret);
        return activity;
    }

    private static IDictionary<string, object> Run(Activity activity) => WorkflowInvoker.Invoke(activity, TimeSpan.FromSeconds(30));

    [Fact]
    public void ATaskIsStartedWaitedForAndHandedOver()
    {
        Answers((202, """{"jobId":"t1","status":"running"}"""), (200, """{"jobId":"t1","status":"running"}"""),
            (200, """{"jobId":"t1","status":"completed","result":"42","creditsSpent":12.5}"""));
        var end = Run(WithKey(new RunAgentTask { Goal = "Find it", Reference = "row 7", ContinueTaskId = "t0" }));
        Assert.Equal(("42", "completed", "", 12.5, "t1"), (end["Answer"], end["Status"], end["StoppedEarly"], end["CreditsSpent"], end["TaskId"]));
        Assert.Equal(["POST https://automatio.ai/api/v1/agent", "GET https://automatio.ai/api/v1/agent/t1", "GET https://automatio.ai/api/v1/agent/t1"], calls.Select(c => c.Call));
        var sent = JsonNode.Parse(calls[0].Body)!;
        Assert.Equal(("Find it", "uipath-row 7", "t0"), ((string?)sent["goal"], (string?)sent["idempotencyKey"], (string?)sent["conversationId"]));
        Assert.All(calls, c => Assert.Equal("Bearer made-up-key", c.Key));
    }

    [Fact]
    public void ALongTaskComesBackAsRunningWithItsId()
    {
        Answers((200, """{"jobId":"t1","status":"running"}"""));
        var end = Run(WithKey(new RunAgentTask { Goal = "Find it", MaxWaitMinutes = 1 }));
        Assert.Equal(("running", "", "t1"), (end["Status"], end["Answer"], end["TaskId"]));
        Assert.Equal(1 + 13, calls.Count);
    }

    [Fact]
    public void AQuestionAndAnEarlyEndAreHandedOver()
    {
        Answers((200, """{"jobId":"t1","status":"awaiting_input","awaitingInput":{"kind":"question"}}"""));
        Assert.Equal("awaiting_input", Run(WithKey(new GetAgentTask { TaskId = "t1", MaxWaitMinutes = 5 }))["Status"]);
        Answers((200, """{"jobId":"t1","status":"completed","result":"Half","stoppedEarly":"credit_limit"}"""));
        Assert.Equal("credit_limit", Run(WithKey(new GetAgentTask { TaskId = "t1" }))["StoppedEarly"]);
    }

    [Theory]
    [InlineData("""{"jobId":"t1","status":"failed","result":"It broke."}""", "The task failed. It broke.")]
    [InlineData("""{"jobId":"t1","status":"cancelled"}""", "The task was cancelled. See")]
    [InlineData("""{"jobId":"t1","status":"completed","resultWithheld":"google_data"}""", "shown in Automatio only")]
    public void ATaskWithoutAnAnswerStopsTheWorkflow(string answer, string said)
    {
        Answers((200, answer));
        var error = Assert.Throws<AutomatioException>(() => Run(WithKey(new GetAgentTask { TaskId = "t1" })));
        Assert.Contains(said, error.Message);
        Assert.Contains("https://automatio.ai/chat/t1", error.Message);
    }

    [Fact]
    public void ARepeatedStartKeepsItsIdempotencyKey()
    {
        Answers((503, ""), (202, """{"jobId":"t1","status":"running"}"""), (200, """{"jobId":"t1","status":"completed","result":"ok"}"""));
        Run(WithKey(new RunAgentTask { Goal = "Find it" }));
        Assert.Equal(calls[0].Body, calls[1].Body);
    }

    [Fact]
    public void APaidCallIsNotRepeatedAfterAServerError()
    {
        Answers((500, ""));
        var error = Assert.Throws<AutomatioException>(() => Run(WithKey(new SearchWeb { Query = "x" })));
        Assert.Equal(500, error.StatusCode);
        Assert.Single(calls);
    }

    [Fact]
    public void ARefusalSaysWhatFixesIt()
    {
        Answers((402, """{"error":"The key has reached its limit.","remedy":{"action":"Raise it.","url":"https://automatio.ai/integrations"}}"""));
        Assert.Equal("The key has reached its limit. Raise it. https://automatio.ai/integrations",
            Assert.Throws<AutomatioException>(() => Run(WithKey(new ReadWebPage { Url = "https://example.com" }))).Message);
        Answers((401, "<html>"));
        Assert.Contains("The API key is wrong", Assert.Throws<AutomatioException>(() => Run(WithKey(new ReadWebPage { Url = "https://example.com" }))).Message);
    }

    [Fact]
    public void ASearchReturnsATable()
    {
        Answers((200, """{"success":true,"data":{"results":[{"title":"A","url":"https://a.example","description":"First","date":"2026-01-02"},{"title":"B","url":"https://b.example"}]}}"""));
        var table = Assert.IsType<DataTable>(Run(WithKey(new SearchWeb { Query = "x", Country = "DE" }))["Results"]);
        Assert.Equal(["Title", "Url", "Description", "Date"], table.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        Assert.Equal(["A", "https://a.example", "First", "2026-01-02"], table.Rows[0].ItemArray);
        Assert.Equal(["B", "https://b.example", "", ""], table.Rows[1].ItemArray);
        Assert.Equal("de", (string?)JsonNode.Parse(calls[0].Body)!["country"]);
    }

    [Fact]
    public void APictureIsSavedAndTheKeyStaysWithAutomatio()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "page.png");
            Answers((200, """{"success":true,"data":{"screenshotUrl":"https://pictures.example/1.png"}}"""), (200, "picture"));
            var end = Run(WithKey(new TakeWebScreenshot { Url = "https://example.com", FullPage = true, SaveAs = path }));
            Assert.Equal(("https://pictures.example/1.png", path, "picture"), (end["ScreenshotUrl"], end["SavedPath"], File.ReadAllText(path)));
            Assert.Equal(("GET https://pictures.example/1.png", ""), (calls[1].Call, calls[1].Key));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void AnEmptyFieldIsRefusedBeforeAnyCall()
    {
        Answers((200, "{}"));
        Assert.Contains("Goal is empty", Assert.Throws<ArgumentException>(() => Run(WithKey(new RunAgentTask { Goal = " " }))).Message);
        Assert.Contains("API Key is empty", Assert.Throws<ArgumentException>(() => Run(WithKey(new SearchWeb { Query = "x" }, " "))).Message);
        Assert.Contains("'ApiKey' was not supplied", Assert.Throws<ArgumentException>(() => Run(new SearchWeb { Query = "x" })).Message);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task AStoppedJobCancelsTheTask()
    {
        var waiting = new TaskCompletionSource();
        Use((_, _) => (200, """{"jobId":"t1","status":"running"}"""), (_, stop) =>
        {
            waiting.TrySetResult();
            return Task.Delay(Timeout.Infinite, stop);
        });
        var ended = new TaskCompletionSource<ActivityInstanceState>();
        var app = new WorkflowApplication(WithKey(new RunAgentTask { Goal = "Find it" })) { Completed = e => ended.SetResult(e.CompletionState) };
        app.Run();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));
        app.BeginCancel(app.EndCancel, null);
        Assert.Equal(ActivityInstanceState.Canceled, await ended.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("POST https://automatio.ai/api/v1/agent/t1/cancel", calls[^1].Call);
    }

    /// <summary>Studio finds names, texts, icons and fields only through this file, and says nothing when an entry is wrong.</summary>
    [Fact]
    public void StudioFindsEveryActivity()
    {
        var package = typeof(RunAgentTask).Assembly;
        using var file = package.GetManifestResourceStream(package.GetManifestResourceNames().Single(n => n.EndsWith("ActivitiesMetadata.json")))!;
        var metadata = JsonNode.Parse(file)!;
        var texts = new ResourceManager((string)metadata["resourceManagerName"]!, package);
        var listed = metadata["activities"]!.AsArray();
        Assert.Equal(package.GetExportedTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(Activity))).Select(t => t.FullName).Order(),
            listed.Select(a => (string?)a!["fullName"]).Order());
        foreach (var entry in listed)
        {
            foreach (var text in new[] { "displayNameKey", "descriptionKey", "categoryKey" }) Assert.False(string.IsNullOrEmpty(texts.GetString((string)entry![text]!)));
            Assert.Contains(package.GetManifestResourceNames(), n => n.EndsWith("." + (string)entry!["iconKey"]!));
            var activity = package.GetType((string)entry!["fullName"]!)!;
            var fields = package.GetType((string)entry["viewModelType"]!)!;
            string[] Arguments(Type type, Type kind) => type.GetProperties().Where(p => kind.IsAssignableFrom(p.PropertyType)).Select(p => p.Name).Order().ToArray();
            Assert.Equal(Arguments(activity, typeof(Argument)), fields.GetProperties().Where(p => p.PropertyType.IsGenericType && p.PropertyType.Name.StartsWith("Design") && p.PropertyType.Name.Contains("Argument")).Select(p => p.Name).Order());
        }
    }

    /// <summary>Studio calls InitializeModel when it draws a card. An error there leaves the card without fields.</summary>
    [Fact]
    public void StudioGetsNamesHintsAndOrderOfEveryField()
    {
        var types = typeof(RunAgentTask).Assembly.GetExportedTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(AutomatioViewModel))).ToArray();
        Assert.Equal(5, types.Length);
        foreach (var type in types)
        {
            var model = (AutomatioViewModel)Activator.CreateInstance(type, DispatchProxy.Create<IDesignServices, NoServices>())!;
            type.GetMethod("InitializeModel", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(model, null);
            var fields = type.GetProperties().Where(p => p.DeclaringType!.Assembly == type.Assembly).Select(p => (DesignProperty)p.GetValue(model)!).ToArray();
            Assert.All(fields, field =>
            {
                Assert.False(string.IsNullOrEmpty(field.DisplayName));
                Assert.False(string.IsNullOrEmpty(field.Tooltip));
                Assert.Contains(field.Category, new[] { "Input", "Options", "Output" });
            });
            Assert.Equal(fields.Length, fields.Select(field => field.OrderIndex).Distinct().Count());
            Assert.Equal(2, fields.Count(field => field.IsRequired && field.IsPrincipal));
        }
    }

    public class NoServices : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? arguments) => null;
    }
}
