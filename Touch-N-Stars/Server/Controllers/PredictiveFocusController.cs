using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using NINA.Core.Utility;
using System;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace TouchNStars.Server.Controllers;

public sealed class PredictiveFocusController : WebApiController
{
    [Route(HttpVerbs.Get, "/predictive-focus/status")]
    public Task GetStatus()
    {
        // Resolve on each request. The optional plugin may initialize after this server.
        var snapshot = AppDomain.CurrentDomain.GetData("PINS.PredictiveFocus.Status.v1") as Func<object>;
        HttpContext.Response.Headers["Cache-Control"] = "no-store";
        string json;
        try
        {
            json = JsonSerializer.Serialize(new { Success = true, Installed = snapshot != null, Response = snapshot?.Invoke() });
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
            HttpContext.Response.StatusCode = 500;
            json = JsonSerializer.Serialize(new { Success = false });
        }

        return HttpContext.SendStringAsync(json, "application/json", new UTF8Encoding(false));
    }
}
