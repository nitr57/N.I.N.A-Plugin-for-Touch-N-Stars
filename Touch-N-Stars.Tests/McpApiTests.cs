using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.WebApi;
using Newtonsoft.Json.Linq;
using NINA.Core.Utility;
using TouchNStars.Server.Controllers;
using TouchNStars.Server.Services;
using Xunit;

namespace TouchNStars.Tests;

/// <summary>The MCP settings on a real EmbedIO server, with a settings file of their own.</summary>
public sealed class McpApiTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("tns-mcp-").FullName;
    private readonly Dictionary<string, string> variables = new();
    private readonly List<string> notifications = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly HttpClient client = new();
    private WebServer server;

    private void Start()
    {
        var settings = new McpSettings(Path.Combine(folder, "mcp.json"), name => variables.GetValueOrDefault(name));
        int port = InternalGuiderApiHost.FreePort();
        server = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{port}/").WithMode(HttpListenerMode.EmbedIO))
            .WithWebApi("/api", m => m.WithController(() => new McpController(settings, notifications.Add)));
        _ = server.RunAsync(lifetime.Token);
        client.BaseAddress = new Uri($"http://127.0.0.1:{port}/api/mcp/");
    }

    public void Dispose()
    {
        lifetime.Cancel();
        server?.Dispose();
        client.Dispose();
        lifetime.Dispose();
        Directory.Delete(folder, true);
    }

    private async Task<(int Status, JObject Body, HttpResponseMessage Raw)> Send(HttpMethod method, string path, string body = null, string origin = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (origin != null) request.Headers.Add("Origin", origin);
        var response = await client.SendAsync(request);
        return ((int)response.StatusCode, JObject.Parse(await response.Content.ReadAsStringAsync()), response);
    }

    [Fact]
    public async Task Default_IsOnAndReadOnly()
    {
        Start();
        var (status, body, _) = await Send(HttpMethod.Get, "settings");
        Assert.Equal(200, status);
        var settings = body["Response"];
        Assert.True((bool)settings["Enabled"]);
        Assert.False((bool)settings["Control"]);
        Assert.False((bool)settings["HasToken"]);
        Assert.Equal("4782/mcp", $"{settings["Port"]}{settings["Path"]}");
    }

    [Fact]
    public async Task TheTokenIsShownOnce_AndNeededForControl()
    {
        Start();
        Assert.Equal(409, (await Send(HttpMethod.Put, "settings", "{\"Control\":true}")).Status);

        var created = await Send(HttpMethod.Post, "token");
        string token = (string)created.Body["Response"]["Token"];
        Assert.StartsWith("pins-", token);
        Assert.Contains("no-store", created.Raw.Headers.CacheControl.ToString());
        Assert.False((bool)created.Body["Response"]["Settings"]["Control"]);

        Assert.True((bool)(await Send(HttpMethod.Put, "settings", "{\"control\":true}")).Body["Response"]["Control"]);
        Assert.Equal(2, notifications.Count);
        Assert.DoesNotContain(notifications, message => message.Contains(token));

        var read = await Send(HttpMethod.Get, "settings");
        Assert.True((bool)read.Body["Response"]["HasToken"]);
        Assert.DoesNotContain(token, read.Body.ToString());

        var removed = await Send(HttpMethod.Delete, "token");
        Assert.False((bool)removed.Body["Response"]["Control"]);
        Assert.False((bool)removed.Body["Response"]["HasToken"]);
    }

    [Fact]
    public async Task WhatAVariableDecides_IsRefused()
    {
        variables["PINS_MCP_READONLY"] = "1";
        variables["PINS_MCP_TOKEN"] = "fixed";
        Start();
        var settings = (await Send(HttpMethod.Get, "settings")).Body["Response"];
        Assert.True((bool)settings["ControlFromEnvironment"]);
        Assert.True((bool)settings["TokenFromEnvironment"]);
        Assert.False((bool)settings["EnabledFromEnvironment"]);
        Assert.Equal(409, (await Send(HttpMethod.Put, "settings", "{\"Control\":true}")).Status);
        Assert.Equal(409, (await Send(HttpMethod.Post, "token")).Status);
        Assert.Equal(409, (await Send(HttpMethod.Delete, "token")).Status);
        Assert.Equal(200, (await Send(HttpMethod.Put, "settings", "{\"Enabled\":false}")).Status);
        Assert.Empty(notifications);
    }

    [Theory]
    [InlineData("PUT", "settings")]
    [InlineData("POST", "token")]
    [InlineData("DELETE", "token")]
    public async Task AForeignWebPage_ChangesNothing(string method, string path)
    {
        Start();
        var (status, _, _) = await Send(new HttpMethod(method), path, "{\"Enabled\":false}", "https://example.com");
        Assert.Equal(403, status);
        var settings = (await Send(HttpMethod.Get, "settings")).Body["Response"];
        Assert.True((bool)settings["Enabled"]);
        Assert.False((bool)settings["HasToken"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"Control\":\"yes\"}")]
    [InlineData("{\"Enabled\":")]
    public async Task ABadBody_IsRefused(string body)
    {
        Start();
        Assert.Equal(400, (await Send(HttpMethod.Put, "settings", body)).Status);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("http://192.168.178.20:5000", true)]
    [InlineData("http://10.0.0.5", true)]
    [InlineData("http://100.100.1.2:5000", true)]
    [InlineData("http://[fe80::1]:5000", true)]
    [InlineData("http://pins.local:5000", true)]
    [InlineData("http://pins:5000", true)]
    [InlineData("http://pins.fritz.box:5000", true)]
    [InlineData("https://localhost", true)]
    [InlineData("capacitor://localhost", true)]
    [InlineData("null", false)]
    [InlineData("https://example.com", false)]
    [InlineData("https://192.168.1.5.example.com", false)]
    [InlineData("http://8.8.8.8", false)]
    [InlineData("http://172.32.0.1", false)]
    [InlineData("capacitor://example.com", false)]
    [InlineData("file:///home", false)]
    public void Origin(string origin, bool allowed)
    {
        Assert.Equal(allowed, LocalOrigin.IsAllowed(origin));
    }
}
