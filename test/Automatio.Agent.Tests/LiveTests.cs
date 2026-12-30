using System.Activities;
using System.Data;
using System.Net;
using System.Security;
using Automatio.Agent.Activities;
using Xunit;
using Xunit.Abstractions;

namespace Automatio.Agent.Tests;

/// <summary>Calls the real API and spends credits. Runs only with AUTOMATIO_API_KEY set.</summary>
public class LiveTests(ITestOutputHelper output)
{
    private static readonly string? Key = Environment.GetEnvironmentVariable("AUTOMATIO_API_KEY");

    private IDictionary<string, object> Run(AutomatioActivity activity)
    {
        AutomatioActivity.Connect = key => new AutomatioClient(key);
        var secret = new NetworkCredential("", Key).SecurePassword;
        activity.ApiKey = new InArgument<SecureString>(_ => secret);
        var end = WorkflowInvoker.Invoke(activity, TimeSpan.FromMinutes(6));
        foreach (var (name, value) in end) output.WriteLine($"{name}: {(value is DataTable table ? $"{table.Rows.Count} rows, first {string.Join(" | ", table.Rows[0].ItemArray)}" : value)}");
        return end;
    }

    [Fact]
    public void TheDataActivities()
    {
        if (string.IsNullOrEmpty(Key)) return;
        Assert.NotEqual(0, ((DataTable)Run(new SearchWeb { Query = "NuGet package format" })["Results"]).Rows.Count);
        Assert.Contains("Example Domain", string.Concat(Run(new ReadWebPage { Url = "https://example.com" }).Values));
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        Run(new TakeWebScreenshot { Url = "https://example.com", SaveAs = path });
        try
        {
            Assert.Equal([0x89, 0x50, 0x4E, 0x47], File.ReadAllBytes(path).Take(4));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ATask()
    {
        if (string.IsNullOrEmpty(Key) || Environment.GetEnvironmentVariable("AUTOMATIO_TASK") is null) return;
        var end = Run(new RunAgentTask { Goal = "Read https://example.com and answer with the page's heading only." });
        Assert.Equal("completed", end["Status"]);
        Assert.Contains("Example Domain", (string)end["Answer"]);
    }
}
