#nullable enable
using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using TouchNStars.Server.Models;
using TouchNStars.Server.Services;

namespace TouchNStars.Server.Controllers;

/// <summary>
/// Settings of PINS' MCP server for AI clients: on or off, only read or control, and the token a client needs. This API has
/// no login, so a change is refused from foreign web pages (<see cref="LocalOrigin"/>) and shown to everybody who has the
/// app open. PINS_MCP_* variables win over all of it: PINS_MCP_READONLY=1 rules out control for good.
/// </summary>
public class McpController : WebApiController {
    /// <summary>PINS' own web host, which serves the MCP endpoint.</summary>
    private const int Port = 4782;

    private const string EndpointPath = "/mcp";

    private readonly McpSettings settings;
    private readonly Action<string> notify;

    public McpController() : this(McpSettings.Instance, message => Notification.ShowInformation(message)) {
    }

    /// <summary>For tests: a controller bound to its own settings.</summary>
    public McpController(McpSettings settings, Action<string> notify) {
        this.settings = settings;
        this.notify = notify;
    }

    [Route(HttpVerbs.Get, "/mcp/settings")]
    public ApiResponse GetSettings() => Ok(Describe(settings.Current));

    /// <summary>Body: { "Enabled": bool, "Control": bool }, each optional.</summary>
    [Route(HttpVerbs.Put, "/mcp/settings")]
    public async Task<ApiResponse> PutSettings() {
        bool? enabled;
        bool? control;
        try {
            using var body = JsonDocument.Parse(await HttpContext.GetRequestBodyAsStringAsync());
            enabled = ReadBool(body.RootElement, "Enabled");
            control = ReadBool(body.RootElement, "Control");
        } catch (Exception ex) when (ex is JsonException or FormatException) {
            return Fail(400, $"Invalid body: {ex.Message}");
        }
        if (enabled == null && control == null) {
            return Fail(400, "Enabled or Control is required");
        }
        return Change(() => {
            bool controlBefore = settings.Current.Control;
            var state = settings.Set(enabled, control);
            if (state.Control && !controlBefore) {
                Notify("AI clients with the access code may now control the observatory.");
            }
            return Describe(state);
        });
    }

    /// <summary>Creates the token, which replaces the last one. Only this answer has it; it can't be read again.</summary>
    [Route(HttpVerbs.Post, "/mcp/token")]
    public ApiResponse CreateToken() {
        // No proxy or browser may keep the answer.
        HttpContext.Response.Headers.Set("Cache-Control", "no-store");
        return Change(() => {
            string token = settings.CreateToken();
            Notify("A new access code for AI clients was created; an earlier one no longer works.");
            return new { Token = token, Settings = Describe(settings.Current) };
        });
    }

    [Route(HttpVerbs.Delete, "/mcp/token")]
    public ApiResponse RemoveToken() => Change(() => Describe(settings.RemoveToken()));

    private static object Describe(McpSettingsState state) => new {
        state.Enabled,
        state.Control,
        state.HasToken,
        state.TokenCreated,
        state.EnabledFromEnvironment,
        state.ControlFromEnvironment,
        state.TokenFromEnvironment,
        state.Broken,
        Port,
        Path = EndpointPath
    };

    private ApiResponse Change(Func<object> change) {
        string? origin = HttpContext.Request.Headers["Origin"];
        if (!LocalOrigin.IsAllowed(origin)) {
            Logger.Warning($"MCP settings: refused a change from the web page {origin}");
            return Fail(403, "Open Touch-N-Stars from the local network to change this");
        }
        try {
            return Ok(change());
        } catch (InvalidOperationException ex) {
            return Fail(409, ex.Message);
        } catch (IOException ex) {
            Logger.Error($"MCP settings could not be saved: {ex.Message}");
            return Fail(500, $"The settings could not be saved: {ex.Message}");
        }
    }

    private void Notify(string message) {
        try {
            notify(message);
        } catch (Exception ex) {
            Logger.Warning($"MCP settings: no notification: {ex.Message}");
        }
    }

    private static bool? ReadBool(JsonElement body, string name) {
        if (body.ValueKind != JsonValueKind.Object) {
            throw new FormatException("an object is expected");
        }
        foreach (var property in body.EnumerateObject()) {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) {
                return property.Value.ValueKind switch {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    _ => throw new FormatException($"{name} must be true or false")
                };
            }
        }
        return null;
    }

    private static ApiResponse Ok(object response) => new() { Success = true, Response = response, StatusCode = 200, Type = "McpSettings" };

    private ApiResponse Fail(int status, string error) {
        HttpContext.Response.StatusCode = status;
        return new ApiResponse { Success = false, Error = error, StatusCode = status, Type = "Error" };
    }
}
