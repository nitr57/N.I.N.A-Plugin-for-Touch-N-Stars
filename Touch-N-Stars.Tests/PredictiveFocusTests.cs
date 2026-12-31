using EmbedIO;
using EmbedIO.WebApi;
using Newtonsoft.Json.Linq;
using TouchNStars.Server.Controllers;
using Xunit;

namespace TouchNStars.Tests;

public class PredictiveFocusTests
{
    [Fact]
    public async Task StatusFollowsOptionalPluginLifetime()
    {
        const string key = "PINS.PredictiveFocus.Status.v1";
        var domain = AppDomain.CurrentDomain;
        var address = $"http://127.0.0.1:{InternalGuiderApiHost.FreePort()}/";
        using var server = new WebServer(o => o.WithUrlPrefix(address).WithMode(HttpListenerMode.EmbedIO))
            .WithWebApi("/api", m => m.WithController<PredictiveFocusController>());
        using var lifetime = new CancellationTokenSource();
        _ = server.RunAsync(lifetime.Token);
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        async Task<JObject> Get()
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var response = await client.GetAsync("api/predictive-focus/status");
                    response.EnsureSuccessStatusCode();
                    Assert.True(response.Headers.CacheControl?.NoStore);
                    return JObject.Parse(await response.Content.ReadAsStringAsync());
                }
                catch (HttpRequestException ex) when (ex.StatusCode == null && attempt < 20)
                {
                    await Task.Delay(100);
                }
            }
        }

        try
        {
            Assert.False((bool)(await Get())["Installed"]!);
            domain.SetData(key, (Func<object>)(() => throw new InvalidOperationException("Unavailable")));
            using var failed = await client.GetAsync("api/predictive-focus/status");
            Assert.Equal(System.Net.HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.False((bool)JObject.Parse(await failed.Content.ReadAsStringAsync())["Success"]!);

            domain.SetData(key, (Func<object>)(() => new { State = "learning", Prediction = 0, History = Array.Empty<object>() }));
            var status = await Get();
            Assert.True((bool)status["Success"]!);
            Assert.True((bool)status["Installed"]!);
            Assert.Equal(0, (int)status["Response"]!["Prediction"]!);
            domain.SetData(key, null);
            Assert.False((bool)(await Get())["Installed"]!);
        }
        finally
        {
            domain.SetData(key, null);
            lifetime.Cancel();
        }
    }
}
