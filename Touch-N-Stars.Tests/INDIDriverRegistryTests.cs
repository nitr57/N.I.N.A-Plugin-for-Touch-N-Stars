using System.Net;
using System.Net.Sockets;
using EmbedIO;
using EmbedIO.WebApi;
using Newtonsoft.Json.Linq;
using NINA.INDI.Catalogue;
using TouchNStars.Server.Controllers;
using TouchNStars.Server.Models;
using Xunit;

namespace TouchNStars.Tests;

public class INDIDriverRegistryTests : IDisposable
{
    private readonly string file = Path.GetTempFileName();

    public void Dispose() => File.Delete(file);

    private static IndiDriverEntry Entry(string name, IndiDriverState state = IndiDriverState.Startable, string[]? types = null, string[]? confirmed = null) => new()
    {
        Name = name,
        Label = name + " label",
        State = state,
        Models = ["Model A", "Model B"],
        Manufacturers = ["Maker"],
        Types = types ?? [],
        ConfirmedTypes = confirmed ?? []
    };

    private List<INDIDriverDetails> List(string type, bool all, IndiDriverEntry[] entries, string corrections = "")
    {
        File.WriteAllText(file, corrections);
        return INDIDriverRegistry.Build(type, all, entries, INDIDriverRegistry.ReadCorrections(file), name => name.Contains('@'));
    }

    [Fact]
    public void WithoutParameter_OnlyStartableDriversOfTheType()
    {
        IndiDriverEntry[] entries =
        [
            Entry("indi_a", types: ["focuser", "switches"], confirmed: ["switches"]),
            Entry("indi_b", IndiDriverState.NotOnPath, types: ["focuser"]),
            Entry("indi_c", IndiDriverState.NotInstalled, types: ["focuser"]),
            Entry("indi_d", types: ["camera"]),
            Entry("indi_unknown")
        ];

        var driver = Assert.Single(List("focuser", false, entries));

        Assert.Equal(("indi_a", "indi_a label", "focuser"), (driver.Name, driver.Label, driver.Type));
        Assert.Equal(["focuser", "switches"], driver.Types);
        Assert.Equal(["Model A", "Model B"], driver.Models);

        var all = List("focuser", true, entries);
        Assert.Equal(["indi_a", "indi_b", "indi_c", "indi_d", "indi_unknown"], all.Select(d => d.Name));
        Assert.Equal([true, false, false, true, true], all.Select(d => d.Installed));
        Assert.Equal(["focuser", "focuser", "focuser", "camera", null], all.Select(d => d.Type));
        Assert.Empty(all[4].Types);
    }

    [Fact]
    public void Correction_ChangesTheLabel_ButTheTypeOnlyWhenIndiNamesNone()
    {
        IndiDriverEntry[] entries = [Entry("indi_eaf", types: ["focuser"], confirmed: ["focuser"]), Entry("indi_new")];
        const string corrections = """
            { "camera": [{ "Name": "indi_eaf", "Label": "My EAF", "Type": "camera" }],
              "dome": [{ "Name": "indi_new", "Label": "Roof" }] }
            """;

        Assert.Empty(List("camera", false, entries, corrections));
        Assert.Equal("My EAF", Assert.Single(List("focuser", false, entries, corrections)).Label);
        Assert.Equal("Roof", Assert.Single(List("dome", false, entries, corrections)).Label);
    }

    /// <summary>A mount that is a focuser too, which INDI's driver file does not say.</summary>
    [Fact]
    public void TypeTheUserChose_IsAdded_AlsoWhenIndiNamesAnother()
    {
        const string corrections = """{ "focuser": [{ "Name": "indi_mount", "Type": "focuser", "TypeByUser": true }] }""";
        IndiDriverEntry[] entries = [Entry("indi_mount", types: ["telescope"], confirmed: ["telescope"])];

        Assert.Equal(["telescope", "focuser"], Assert.Single(List("focuser", false, entries, corrections)).Types);
        Assert.Single(List("telescope", false, entries, corrections));
        Assert.Empty(List("focuser", false, entries, corrections.Replace("true", "false")));
    }

    [Fact]
    public void PackageNameAsLabel_DoesNotReplaceTheModelName()
    {
        IndiDriverEntry[] entries = [Entry("indi_svbony_ccd", types: ["camera"], confirmed: ["camera"])];

        var driver = Assert.Single(List("camera", false, entries, """{ "camera": [{ "Name": "indi_svbony_ccd", "Label": "indi-svbony" }] }"""));

        Assert.Equal("indi_svbony_ccd label", driver.Label);
    }

    [Fact]
    public void EntryTheDaemonMadeUp_IsNoCorrection()
    {
        const string corrections = """{ "switches": [{ "Name": "indi_new", "Label": "NEW", "Type": "switches", "Auto": true }] }""";
        IndiDriverEntry[] entries = [Entry("indi_new", types: ["focuser"])];

        Assert.Empty(List("switches", false, entries, corrections));
        Assert.Equal("indi_new label", Assert.Single(List("focuser", false, entries, corrections)).Label);
        Assert.Empty(List("switches", true, [], corrections));
    }

    /// <summary>A package whose driver file names indi_myfocuserpro2, but which installs indi_myfocuserpro2_focus.</summary>
    [Fact]
    public void EntryTheDaemonMadeUp_NamesTheTypeNobodyElseKnows()
    {
        const string corrections = """{ "focuser": [{ "Name": "indi_myfocuserpro2_focus", "Label": "Gemini EAF", "Type": "focuser", "Auto": true }] }""";
        IndiDriverEntry[] entries =
        [
            Entry("indi_myfocuserpro2", IndiDriverState.NotInstalled, types: ["focuser"], confirmed: ["focuser"]),
            Entry("indi_myfocuserpro2_focus")
        ];

        var driver = Assert.Single(List("focuser", false, entries, corrections));

        Assert.Equal(("indi_myfocuserpro2_focus", "Gemini EAF"), (driver.Name, driver.Label));
        Assert.Equal(["focuser"], driver.Types);
    }

    /// <summary>INDI has no interface for safety monitors: after its first run the driver is confirmed as a weather station.</summary>
    [Fact]
    public void SafetyMonitorOfTheUser_StaysOne_AfterTheDriverReportedWeather()
    {
        const string corrections = """{ "safetymonitor": [{ "Name": "indi_cloudwatch", "Type": "safetymonitor" }] }""";
        IndiDriverEntry[] before = [Entry("indi_cloudwatch")];
        IndiDriverEntry[] after = [Entry("indi_cloudwatch", types: ["weather"], confirmed: ["weather"])];

        Assert.Single(List("safetymonitor", false, before, corrections));
        Assert.Single(List("safetymonitor", false, after, corrections));
        Assert.Equal(["weather", "safetymonitor"], Assert.Single(List("weather", false, after, corrections)).Types);
        Assert.Empty(List("safetymonitor", false, after));
        Assert.Empty(List("safetymonitor", false, after, """{ "safetymonitor": [{ "Name": "indi_cloudwatch", "Auto": true }] }"""));
    }

    [Fact]
    public void ExampleEntry_NeverShowsUp()
    {
        const string corrections = """{ "filterwheel": [{ "Name": "indi_example", "Label": "Example Filter Wheel", "Type": "filterwheel" }] }""";

        Assert.Empty(List("filterwheel", true, [], corrections));
    }

    [Fact]
    public void EntryTheCatalogueCannotFind_IsKept_WhenStartable()
    {
        const string corrections = """[{ "Name": "Dome@host:7624", "Label": "Remote", "Type": "dome" }, { "Name": "gone", "Type": "dome" }]""";

        Assert.Equal("Remote", Assert.Single(List("dome", false, [], corrections)).Label);
        Assert.Equal(["Dome@host:7624", "gone"], List("dome", true, [], corrections).Select(d => d.Name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ broken")]
    [InlineData("42")]
    [InlineData("""{ "camera": 5, "dome": [1, null, { "Name": 7 }] }""")]
    public void UnusableFile_MeansNoCorrections(string content)
    {
        Assert.Equal("indi_a label", Assert.Single(List("dome", false, [Entry("indi_a", types: ["dome"])], content)).Label);
    }

    /// <summary>Older apps read Success, Response[].Name, Label and Type, over real HTTP and with this machine's drivers.</summary>
    [Theory]
    [InlineData("camera")]
    [InlineData("dome")]
    [InlineData("filterwheel")]
    [InlineData("flatpanel")]
    [InlineData("focuser")]
    [InlineData("rotator")]
    [InlineData("safetymonitor")]
    [InlineData("switches")]
    [InlineData("telescope")]
    [InlineData("weather")]
    public async Task Endpoint_KeepsPathAndFormat(string type)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var lifetime = new CancellationTokenSource();
        using var server = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{port}/").WithMode(HttpListenerMode.EmbedIO))
            .WithWebApi("/api", m => m.WithController<INDIController>());
        _ = server.RunAsync(lifetime.Token);
        while (server.State != WebServerState.Listening) await Task.Delay(10);

        using var client = new HttpClient();
        var json = JObject.Parse(await client.GetStringAsync($"http://127.0.0.1:{port}/api/indi/{type}"));
        lifetime.Cancel();

        Assert.Equal(["Error", "Response", "StatusCode", "Success", "Type"], json.Properties().Select(p => p.Name).Order());
        Assert.True((bool)json["Success"]!);
        Assert.Equal(200, (int)json["StatusCode"]!);
        Assert.Equal("INDIDrivers", (string?)json["Type"]);

        foreach (var driver in Assert.IsType<JArray>(json["Response"]))
        {
            Assert.False(string.IsNullOrEmpty((string?)driver["Name"]));
            Assert.False(string.IsNullOrEmpty((string?)driver["Label"]));
            Assert.Equal(type, (string?)driver["Type"]);
            Assert.True((bool)driver["Installed"]!);
        }
    }
}
