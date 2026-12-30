using System.Activities.DesignViewModels;
using System.Data;
using System.Security;

namespace Automatio.Agent.Activities.ViewModels;

/// <summary>Names, hints and order of the fields in Studio.</summary>
public abstract class AutomatioViewModel(IDesignServices services) : DesignPropertiesViewModel(services)
{
    private int order;

    /// <summary>The API key.</summary>
    public DesignInArgument<SecureString> ApiKey { get; set; } = new() { Name = nameof(ApiKey) };

    /// <inheritdoc />
    protected override void InitializeModel()
    {
        base.InitializeModel();
        Fields();
        Show(ApiKey, "API Key", "Create a key at automatio.ai under Integrations, API Keys. Keep it in a credential asset and pass its password.", main: true, required: true);
        Outputs();
        PersistValuesChangedDuringInit();
    }

    /// <summary>The inputs of one activity.</summary>
    private protected abstract void Fields();

    /// <summary>The outputs of one activity.</summary>
    private protected abstract void Outputs();

    private protected void Show(DesignProperty field, string name, string hint, bool main = false, bool required = false, string category = "Input")
    {
        field.DisplayName = name;
        field.Tooltip = hint;
        field.IsPrincipal = main;
        field.IsRequired = required;
        field.Category = category;
        field.OrderIndex = order++;
    }

    private protected void ShowOutput(DesignProperty field, string name, string hint) => Show(field, name, hint, category: "Output");
}

/// <summary>The outputs the two activities for tasks share.</summary>
public abstract class AgentTaskViewModel(IDesignServices services) : AutomatioViewModel(services)
{
    /// <summary>The agent's answer.</summary>
    public DesignOutArgument<string> Answer { get; set; } = new() { Name = nameof(Answer) };

    /// <summary>The status.</summary>
    public DesignOutArgument<string> Status { get; set; } = new() { Name = nameof(Status) };

    /// <summary>Why the task ended early.</summary>
    public DesignOutArgument<string> StoppedEarly { get; set; } = new() { Name = nameof(StoppedEarly) };

    /// <summary>The credits spent.</summary>
    public DesignOutArgument<double> CreditsSpent { get; set; } = new() { Name = nameof(CreditsSpent) };

    private protected override void Outputs()
    {
        ShowOutput(Answer, "Answer", "The agent's answer. Empty while the task has not ended.");
        ShowOutput(Status, "Status", "completed, running or awaiting_input. With awaiting_input, answer the agent's question in Automatio.");
        ShowOutput(StoppedEarly, "Stopped Early", "Why a completed task ended before the agent was done, for example credit_limit. Empty when it ended by itself.");
        ShowOutput(CreditsSpent, "Credits Spent", "The credits the task has spent so far.");
    }
}

/// <summary>Run Agent Task.</summary>
public sealed class RunAgentTaskViewModel(IDesignServices services) : AgentTaskViewModel(services)
{
    /// <summary>The goal.</summary>
    public DesignInArgument<string> Goal { get; set; } = new() { Name = nameof(Goal) };

    /// <summary>The longest wait.</summary>
    public DesignInArgument<int> MaxWaitMinutes { get; set; } = new() { Name = nameof(MaxWaitMinutes) };

    /// <summary>An earlier task.</summary>
    public DesignInArgument<string> ContinueTaskId { get; set; } = new() { Name = nameof(ContinueTaskId) };

    /// <summary>The reference.</summary>
    public DesignInArgument<string> Reference { get; set; } = new() { Name = nameof(Reference) };

    /// <summary>The task's ID.</summary>
    public DesignOutArgument<string> TaskId { get; set; } = new() { Name = nameof(TaskId) };

    private protected override void Fields()
    {
        Show(Goal, "Goal", "What the agent should do, in plain words. It sees only this text, so name the page, the format and what to leave out.", main: true, required: true);
        Show(MaxWaitMinutes, "Max Wait (Minutes)", "How long to wait for the answer. A task that takes longer goes on, and Get Agent Task reads its answer later.", category: "Options");
        Show(ContinueTaskId, "Continue Task ID", "The Task ID of an earlier task. The agent then knows what was done in it.", category: "Options");
        Show(Reference, "Reference", "The same reference with the same goal never starts a second task. Use the reference of a queue item, so that a retry does not pay twice.", category: "Options");
    }

    private protected override void Outputs()
    {
        base.Outputs();
        ShowOutput(TaskId, "Task ID", "Pass it to Get Agent Task to read a longer task later.");
    }
}

/// <summary>Get Agent Task.</summary>
public sealed class GetAgentTaskViewModel(IDesignServices services) : AgentTaskViewModel(services)
{
    /// <summary>The task's ID.</summary>
    public DesignInArgument<string> TaskId { get; set; } = new() { Name = nameof(TaskId) };

    /// <summary>The longest wait.</summary>
    public DesignInArgument<int> MaxWaitMinutes { get; set; } = new() { Name = nameof(MaxWaitMinutes) };

    private protected override void Fields()
    {
        Show(TaskId, "Task ID", "The Task ID that Run Agent Task returned.", main: true, required: true);
        Show(MaxWaitMinutes, "Max Wait (Minutes)", "How long to wait when the task still runs. 0 looks once.", category: "Options");
    }
}

/// <summary>Search the Web.</summary>
public sealed class SearchWebViewModel(IDesignServices services) : AutomatioViewModel(services)
{
    /// <summary>The query.</summary>
    public DesignInArgument<string> Query { get; set; } = new() { Name = nameof(Query) };

    /// <summary>The country.</summary>
    public DesignInArgument<string> Country { get; set; } = new() { Name = nameof(Country) };

    /// <summary>The results.</summary>
    public DesignOutArgument<DataTable> Results { get; set; } = new() { Name = nameof(Results) };

    private protected override void Fields()
    {
        Show(Query, "Query", "What to search for.", main: true, required: true);
        Show(Country, "Country", "Two letters, for example de, for local results. Leave it empty for a general question.", category: "Options");
    }

    private protected override void Outputs() =>
        ShowOutput(Results, "Results", "A table with the columns Title, Url, Description and Date.");
}

/// <summary>Read Web Page.</summary>
public sealed class ReadWebPageViewModel(IDesignServices services) : AutomatioViewModel(services)
{
    /// <summary>The address.</summary>
    public DesignInArgument<string> Url { get; set; } = new() { Name = nameof(Url) };

    /// <summary>The text.</summary>
    public DesignOutArgument<string> Content { get; set; } = new() { Name = nameof(Content) };

    /// <summary>The title.</summary>
    public DesignOutArgument<string> Title { get; set; } = new() { Name = nameof(Title) };

    private protected override void Fields() =>
        Show(Url, "Page Address", "The address of a public page, for example https://example.com.", main: true, required: true);

    private protected override void Outputs()
    {
        ShowOutput(Content, "Content", "The main text of the page, as Markdown.");
        ShowOutput(Title, "Title", "The title of the page.");
    }
}

/// <summary>Take Web Screenshot.</summary>
public sealed class TakeWebScreenshotViewModel(IDesignServices services) : AutomatioViewModel(services)
{
    /// <summary>The address.</summary>
    public DesignInArgument<string> Url { get; set; } = new() { Name = nameof(Url) };

    /// <summary>The whole page.</summary>
    public DesignInArgument<bool> FullPage { get; set; } = new() { Name = nameof(FullPage) };

    /// <summary>The file.</summary>
    public DesignInArgument<string> SaveAs { get; set; } = new() { Name = nameof(SaveAs) };

    /// <summary>The link.</summary>
    public DesignOutArgument<string> ScreenshotUrl { get; set; } = new() { Name = nameof(ScreenshotUrl) };

    /// <summary>The saved file.</summary>
    public DesignOutArgument<string> SavedPath { get; set; } = new() { Name = nameof(SavedPath) };

    private protected override void Fields()
    {
        Show(Url, "Page Address", "The address of a public page, for example https://example.com.", main: true, required: true);
        Show(FullPage, "Full Page", "Takes the whole page instead of its first screen.", category: "Options");
        Show(SaveAs, "Save As", "Where to save the picture, for example page.png. Leave it empty to get the link only.", category: "Options");
    }

    private protected override void Outputs()
    {
        ShowOutput(ScreenshotUrl, "Screenshot Link", "A link to the picture. It works for a limited time.");
        ShowOutput(SavedPath, "Saved Path", "The full path of the saved picture.");
    }
}
