using TouchNStars.Server.Models;
using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces;
using NINA.INDI;
using NINA.INDI.Catalogue;
using NINA.INDI.Devices;
using NINA.INDI.Model;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Threading.Tasks;
using TouchNStars.Server.Services;

namespace TouchNStars.Server.Controllers;

/// <summary>
/// API Controller for INDI driver management
/// </summary>
public class INDIController : WebApiController
{
    /// <summary>
    /// GET /api/indi/devices - List every INDI device currently visible to the embedded indiserver,
    /// together with its driver metadata and connection state. Drivers only appear once NINA (or
    /// another client of the same server) has loaded them.
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/devices")]
    public ApiResponse GetActiveDevices()
    {
        try
        {
            var devices = INDIClient.Instance.GetDeviceSnapshots()
                .Select(d => new
                {
                    d.Device,
                    d.DriverExec,
                    d.DriverName,
                    d.Version,
                    d.Interface,
                    d.Connected,
                    PropertyCount = d.Properties.Count
                })
                .OrderBy(d => d.Device, StringComparer.OrdinalIgnoreCase)
                .ToList();

            HttpContext.Response.StatusCode = 200;
            return new ApiResponse { Success = true, Response = devices, StatusCode = 200, Type = "INDIDevices" };
        }
        catch (Exception ex)
        {
            Logger.Error($"Error retrieving active INDI devices: {ex}");
            return ErrorResponse("An unexpected error occurred while retrieving active INDI devices");
        }
    }

    /// <summary>
    /// GET /api/indi/properties[?device=Name] - Return the full property tree for all devices, or for
    /// a single device when the query parameter is supplied. This is the generic surface that backs
    /// the INDI control panel: every property of every type is included, whatever it is.
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/properties")]
    public ApiResponse GetProperties([QueryField] string device)
    {
        try
        {
            var snapshots = INDIClient.Instance.GetDeviceSnapshots(string.IsNullOrWhiteSpace(device) ? null : device);

            HttpContext.Response.StatusCode = 200;
            return new ApiResponse { Success = true, Response = snapshots, StatusCode = 200, Type = "INDIProperties" };
        }
        catch (Exception ex)
        {
            Logger.Error($"Error retrieving INDI properties: {ex}");
            return ErrorResponse("An unexpected error occurred while retrieving INDI properties");
        }
    }

    /// <summary>
    /// POST /api/indi/properties/refresh[?device=Name] - Ask the server to re-send property definitions
    /// (getProperties). Useful right after opening the control panel to force a fresh snapshot.
    /// </summary>
    [Route(HttpVerbs.Post, "/indi/properties/refresh")]
    public ApiResponse RefreshProperties([QueryField] string device)
    {
        try
        {
            INDIClient.Instance.GetProperties(string.IsNullOrWhiteSpace(device) ? null : device);

            HttpContext.Response.StatusCode = 200;
            return new ApiResponse { Success = true, Response = "Property refresh requested", StatusCode = 200, Type = "INDIRefresh" };
        }
        catch (Exception ex)
        {
            Logger.Error($"Error refreshing INDI properties: {ex}");
            return ErrorResponse("An unexpected error occurred while refreshing INDI properties");
        }
    }

    /// <summary>
    /// POST /api/indi/properties/set - Write a writable property on any device.
    /// Body: { "device": "Telescope Simulator", "property": "EQUATORIAL_EOD_COORD",
    ///         "elements": { "RA": 12.34, "DEC": 56.7 } }
    /// Switch elements accept true/false (or "On"/"Off"); switch rules are honored server-side.
    /// </summary>
    [Route(HttpVerbs.Post, "/indi/properties/set")]
    public async Task<ApiResponse> SetProperty()
    {
        try
        {
            var body = await HttpContext.GetRequestDataAsync<Dictionary<string, object>>();

            var device = body != null && body.TryGetValue("device", out var d) ? d?.ToString() : null;
            var property = body != null && body.TryGetValue("property", out var p) ? p?.ToString() : null;

            if (string.IsNullOrWhiteSpace(device) || string.IsNullOrWhiteSpace(property))
            {
                return ErrorResponse("Body must contain 'device' and 'property'", 400);
            }

            if (body == null || !body.TryGetValue("elements", out var elementsObj)
                || elementsObj is not IDictionary<string, object> elements
                || elements.Count == 0)
            {
                return ErrorResponse("Body must contain a non-empty 'elements' object", 400);
            }

            if (!INDIClient.Instance.SetProperty(device, property, elements, out var error))
            {
                return ErrorResponse(error ?? "Failed to set property", 400);
            }

            HttpContext.Response.StatusCode = 200;
            return new ApiResponse
            {
                Success = true,
                Response = new { device, property },
                StatusCode = 200,
                Type = "INDISetProperty"
            };
        }
        catch (Exception ex)
        {
            Logger.Error($"Error setting INDI property: {ex}");
            return ErrorResponse("An unexpected error occurred while setting the INDI property");
        }
    }

    /// <summary>
    /// GET /api/indi/mount/slew-rates[?device=Name] - Describe how the connected INDI mount lets a
    /// client choose its manual (MoveAxis) slew rate. Returns a SlewRateCapability: discrete named
    /// switch steps, a continuous numeric °/s range, or none. The frontend should render its rate
    /// control from this instead of assuming a fixed scale. Defaults to the first connected mount.
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/mount/slew-rates")]
    public ApiResponse GetMountSlewRates([QueryField] string device)
    {
        try
        {
            if (NativeOnStepXMount(device) is { } onStepX)
            {
                HttpContext.Response.StatusCode = 200;
                return new ApiResponse { Success = true, Response = OnStepXSlewRates(onStepX), StatusCode = 200, Type = "INDIMountSlewRates" };
            }

            var mount = INDIClient.Instance.GetRegisteredDevice<INDITelescope>(
                string.IsNullOrWhiteSpace(device) ? null : device);
            if (mount == null)
            {
                if (GenericMount.Connected(device) is { } generic)
                {
                    HttpContext.Response.StatusCode = 200;
                    return new ApiResponse { Success = true, Response = GenericMount.Capability(generic), StatusCode = 200, Type = "INDIMountSlewRates" };
                }

                return ErrorResponse("No mount is currently connected", 404);
            }

            var capability = mount.GetSlewRateCapability();
            HttpContext.Response.StatusCode = 200;
            return new ApiResponse { Success = true, Response = capability, StatusCode = 200, Type = "INDIMountSlewRates" };
        }
        catch (Exception ex)
        {
            Logger.Error($"Error retrieving INDI mount slew rates: {ex}");
            return ErrorResponse("An unexpected error occurred while retrieving mount slew rates");
        }
    }

    /// <summary>
    /// POST /api/indi/mount/slew-rate - Select the mount's manual slew rate.
    /// Body: { "device": "EQMod Mount", "index": 3 } for discrete drivers, or
    ///       { "device": "Telescope Simulator", "value": 1.5 } (°/s) for continuous drivers.
    /// The selector must match the driver's capability kind; 'device' is optional and defaults
    /// to the first connected mount.
    /// </summary>
    [Route(HttpVerbs.Post, "/indi/mount/slew-rate")]
    public async Task<ApiResponse> SetMountSlewRate()
    {
        try
        {
            var body = await HttpContext.GetRequestDataAsync<Dictionary<string, object>>();
            var device = body != null && body.TryGetValue("device", out var d) ? d?.ToString() : null;

            if (NativeOnStepXMount(device) is { } onStepX)
            {
                if (body == null || !body.TryGetValue("index", out var onStepXIndexObj)
                    || !int.TryParse(onStepXIndexObj?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var onStepXIndex))
                {
                    return ErrorResponse("This mount uses discrete slew rates; send 'index'", 400);
                }
                if (onStepXIndex < 0 || onStepXIndex >= onStepX.MoveRatesDegreesPerSecond.Count)
                {
                    return ErrorResponse($"Slew rate index must be 0-{onStepX.MoveRatesDegreesPerSecond.Count - 1}", 400);
                }
                try
                {
                    onStepX.SelectMoveRate(onStepXIndex);
                }
                catch (InvalidOperationException ex)
                {
                    return ErrorResponse(ex.Message, 400);
                }
                HttpContext.Response.StatusCode = 200;
                return new ApiResponse { Success = true, Response = new { device = onStepX.DisplayName, index = onStepXIndex }, StatusCode = 200, Type = "INDIMountSlewRate" };
            }

            var mount = INDIClient.Instance.GetRegisteredDevice<INDITelescope>(
                string.IsNullOrWhiteSpace(device) ? null : device);
            if (mount == null)
            {
                if (GenericMount.Connected(device) is { } generic)
                {
                    return SetGenericMountSlewRate(generic, body);
                }

                return ErrorResponse("No mount is currently connected", 404);
            }

            var capability = mount.GetSlewRateCapability();

            if (body != null && body.TryGetValue("index", out var indexObj)
                && int.TryParse(indexObj?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            {
                if (capability.Kind != SlewRateKind.Discrete)
                {
                    return ErrorResponse("This mount does not use discrete slew rates; send 'value' instead", 400);
                }
                mount.SetSlewRateIndex(index);
                HttpContext.Response.StatusCode = 200;
                return new ApiResponse { Success = true, Response = new { device = mount.DeviceName, index }, StatusCode = 200, Type = "INDIMountSlewRate" };
            }

            if (body != null && body.TryGetValue("value", out var valueObj)
                && double.TryParse(valueObj?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                if (capability.Kind != SlewRateKind.Continuous)
                {
                    return ErrorResponse("This mount does not use a continuous slew rate; send 'index' instead", 400);
                }
                mount.SetSlewRateValue(value);
                HttpContext.Response.StatusCode = 200;
                return new ApiResponse { Success = true, Response = new { device = mount.DeviceName, value }, StatusCode = 200, Type = "INDIMountSlewRate" };
            }

            return ErrorResponse("Body must contain an integer 'index' (discrete) or a numeric 'value' (continuous)", 400);
        }
        catch (Exception ex)
        {
            Logger.Error($"Error setting INDI mount slew rate: {ex}");
            return ErrorResponse("An unexpected error occurred while setting the mount slew rate");
        }
    }

    /// <summary>
    /// POST /api/indi/mount/slew-rate for a mount that is neither OnStepX nor INDI (e.g. ASCOM Alpaca): 'index' or
    /// 'value' must match the kind GenericMount.Capability reports.
    /// </summary>
    private ApiResponse SetGenericMountSlewRate(ITelescope mount, Dictionary<string, object> body)
    {
        string error;
        if (body != null && body.TryGetValue("index", out var indexObj)
            && int.TryParse(indexObj?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
        {
            if (!GenericMount.TrySelectIndex(mount, index, out error))
            {
                return ErrorResponse(error, 400);
            }

            HttpContext.Response.StatusCode = 200;
            return new ApiResponse { Success = true, Response = new { device = mount.DisplayName, index }, StatusCode = 200, Type = "INDIMountSlewRate" };
        }

        if (body != null && body.TryGetValue("value", out var valueObj)
            && double.TryParse(valueObj?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            if (!GenericMount.TrySelectValue(mount, value, out error))
            {
                return ErrorResponse(error, 400);
            }

            HttpContext.Response.StatusCode = 200;
            return new ApiResponse { Success = true, Response = new { device = mount.DisplayName, value }, StatusCode = 200, Type = "INDIMountSlewRate" };
        }

        return ErrorResponse("Body must contain an integer 'index' (discrete) or a numeric 'value' (continuous)", 400);
    }

    /// <summary>
    /// The mount connected in NINA when it is pins' native OnStepX driver rather than an INDI mount. It has OnStep's ten
    /// move rates, offered with the same names and indices INDI's LX200_OnStep uses, so the client is unchanged. A request
    /// naming another device is meant for an INDI mount.
    /// </summary>
    internal static OnStepXTelescope NativeOnStepXMount(string device = null)
        => TouchNStars.Mediators?.Telescope?.GetDevice() is OnStepXTelescope { Connected: true } mount
            && (string.IsNullOrWhiteSpace(device) || device == mount.DisplayName || device == mount.Name)
            ? mount
            : null;

    private static SlewRateCapability OnStepXSlewRates(OnStepXTelescope mount)
    {
        var rates = mount.MoveRatesDegreesPerSecond;
        var options = new List<SlewRateOption>(rates.Count);
        for (int i = 0; i < rates.Count; i++)
        {
            options.Add(new SlewRateOption
            {
                Index = i,
                Name = i.ToString(CultureInfo.InvariantCulture),
                Label = OnStepXTelescope.MoveRateLabels[i],
                IsSelected = i == mount.SelectedMoveRate,
                EstimatedRateDps = rates[i]
            });
        }
        return new SlewRateCapability { Kind = SlewRateKind.Discrete, PropertyName = "TELESCOPE_SLEW_RATE", Options = options };
    }

    /// <summary>
    /// GET /api/indi/messages[?limit=200] - Return the most recent human-readable INDI messages
    /// (driver/server log lines) with their timestamps, oldest first.
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/messages")]
    public ApiResponse GetMessages([QueryField] int limit)
    {
        try
        {
            var messages = INDIClient.Instance.GetMessages(limit > 0 ? limit : 200);

            HttpContext.Response.StatusCode = 200;
            return new ApiResponse { Success = true, Response = messages, StatusCode = 200, Type = "INDIMessages" };
        }
        catch (Exception ex)
        {
            Logger.Error($"Error retrieving INDI messages: {ex}");
            return ErrorResponse("An unexpected error occurred while retrieving INDI messages");
        }
    }

    private ApiResponse ErrorResponse(string error, int statusCode = 500)
    {
        HttpContext.Response.StatusCode = statusCode;
        return new ApiResponse { Success = false, Error = error, StatusCode = statusCode, Type = "Error" };
    }

    // The driver lists below hold the drivers that can be started. With ?all=true they also hold those that can't
    // (Installed = false) and those whose device types are not known yet (Types empty).

    /// <summary>
    /// GET /api/indi/camera - Get available INDI camera drivers
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/camera")]
    public Task<ApiResponse> GetCameraDrivers([QueryField] bool all)
    {
        return GetDriversByType("camera", all);
    }

    /// <summary>
    /// GET /api/indi/focuser - Get available INDI focuser drivers
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/focuser")]
    public Task<ApiResponse> GetFocuserDrivers([QueryField] bool all)
    {
        return GetDriversByType("focuser", all);
    }

    /// <summary>
    /// GET /api/indi/filterwheel - Get available INDI filterwheel drivers
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/filterwheel")]
    public Task<ApiResponse> GetFilterwheelDrivers([QueryField] bool all)
    {
        return GetDriversByType("filterwheel", all);
    }

    /// <summary>
    /// GET /api/indi/rotator - Get available INDI rotator drivers
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/rotator")]
    public Task<ApiResponse> GetRotatorDrivers([QueryField] bool all)
    {
        return GetDriversByType("rotator", all);
    }

    /// <summary>
    /// GET /api/indi/telescope - Get available INDI telescope mount drivers
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/telescope")]
    public Task<ApiResponse> GetTelescopeDrivers([QueryField] bool all)
    {
        return GetDriversByType("telescope", all);
    }

    /// <summary>
    /// GET /api/indi/weather - Get available INDI weather device drivers
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/weather")]
    public Task<ApiResponse> GetWeatherDrivers([QueryField] bool all)
    {
        return GetDriversByType("weather", all);
    }

    /// <summary>
    /// GET /api/indi/switches - Get available INDI switch/power device drivers
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/switches")]
    public Task<ApiResponse> GetSwitchDrivers([QueryField] bool all)
    {
        return GetDriversByType("switches", all);
    }

    /// <summary>
    /// GET /api/indi/flatpanel - Get available INDI flat panel drivers
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/flatpanel")]
    public Task<ApiResponse> GetFlatpanelDrivers([QueryField] bool all)
    {
        return GetDriversByType("flatpanel", all);
    }

    /// <summary>
    /// GET /api/indi/safetymonitor - Get available INDI safety monitor drivers
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/safetymonitor")]
    public Task<ApiResponse> GetSafetymonitorDrivers([QueryField] bool all)
    {
        return GetDriversByType("safetymonitor", all);
    }

    /// <summary>
    /// GET /api/indi/dome - Get available INDI dome drivers
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/dome")]
    public Task<ApiResponse> GetDomeDrivers([QueryField] bool all)
    {
        return GetDriversByType("dome", all);
    }

    /// <summary>
    /// GET /api/indi/setup - Check the INDI installation: is indiserver installed and running, does another program's server
    /// block the port, which drivers can't be started or found no device, and the server's last log lines
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/setup")]
    public async Task<ApiResponse> GetSetup()
    {
        try
        {
            var setup = await IndiSetup.CheckAsync(HttpContext.CancellationToken);

            HttpContext.Response.StatusCode = 200;
            return new ApiResponse
            {
                Success = true,
                Response = new
                {
                    setup.ServerInstalled,
                    ServerState = setup.ServerState.ToString(),
                    setup.ForeignServer,
                    setup.InstallCommand,
                    setup.InstallsPinsBuild,
                    setup.StartableDrivers,
                    setup.DriversNotOnPath,
                    setup.DriversWithoutDevice,
                    setup.ServerLog
                },
                StatusCode = 200,
                Type = "INDISetup"
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Error($"Error checking the INDI setup: {ex}");
            return ErrorResponse("An unexpected error occurred while checking the INDI setup");
        }
    }

    /// <summary>
    /// POST /api/indi/drivers/rescan - Search for installed drivers again, e.g. after a package was installed. Also starts
    /// indiserver when it could not be started before
    /// </summary>
    [Route(HttpVerbs.Post, "/indi/drivers/rescan")]
    public async Task<ApiResponse> RescanDrivers()
    {
        try
        {
            var drivers = await IndiDriverCatalogue.Instance.RescanAsync(HttpContext.CancellationToken);
            bool serverReady = await INDIClient.Instance.RetryServerStartAsync(HttpContext.CancellationToken);

            HttpContext.Response.StatusCode = 200;
            return new ApiResponse
            {
                Success = true,
                Response = new
                {
                    StartableDrivers = drivers.Count(driver => driver.State == IndiDriverState.Startable),
                    ServerReady = serverReady
                },
                StatusCode = 200,
                Type = "INDIRescan"
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Error($"Error searching for INDI drivers: {ex}");
            return ErrorResponse("An unexpected error occurred while searching for INDI drivers");
        }
    }

    /// <summary>
    /// GET /api/indi/serialports - Get available serial ports for INDI connections
    /// Returns objects with port name and description (manufacturer/product from sysfs on Linux)
    /// </summary>
    [Route(HttpVerbs.Get, "/indi/serialports")]
    public ApiResponse GetAvailableSerialPorts()
    {
        try
        {
            var portNames = SerialPort.GetPortNames().OrderBy(s => s).ToArray();
            var portInfos = portNames.Select(p => new
            {
                Port = p,
                Description = GetSerialPortDescription(p)
            }).ToList();

            var byIdLinks = GetSerialLinks("/dev/serial/by-id");
            var byPathLinks = GetSerialLinks("/dev/serial/by-path");

            HttpContext.Response.StatusCode = 200;
            return new ApiResponse
            {
                Success = true,
                Response = new { Ports = portInfos, ByIdLinks = byIdLinks, ByPathLinks = byPathLinks },
                StatusCode = 200,
                Type = "SerialPorts"
            };
        }
        catch (Exception ex)
        {
            Logger.Error($"Unexpected error while retrieving available serial ports: {ex}");
            HttpContext.Response.StatusCode = 500;
            return new ApiResponse
            {
                Success = false,
                Error = "An unexpected error occurred while retrieving serial ports",
                StatusCode = 500,
                Type = "Error"
            };
        }
    }

    private static string GetSerialPortDescription(string portName)
    {
        try
        {
            var ttyName = Path.GetFileName(portName); // e.g. "ttyUSB0"

            // Same approach as UsbDeviceWatcher: enumerate /sys/bus/usb/devices
            var usbDevicesPath = "/sys/bus/usb/devices";
            if (!Directory.Exists(usbDevicesPath))
                return "";

            // Look through USB interface directories (e.g. 3-2:1.0) for one that contains our tty
            foreach (var dir in Directory.GetDirectories(usbDevicesPath))
            {
                var dirName = Path.GetFileName(dir);
                // Interface directories contain a colon (e.g. "3-2:1.0")
                if (!dirName.Contains(':'))
                    continue;

                var ttySubDir = Path.Combine(dir, ttyName);
                if (!Directory.Exists(ttySubDir))
                    continue;

                // Found the interface that owns this tty port
                // The parent USB device dir is the part before the colon (e.g. "3-2")
                var parentDeviceName = dirName.Split(':')[0];
                var parentDevicePath = Path.Combine(usbDevicesPath, parentDeviceName);

                var manufacturer = ReadSysfsFile(Path.Combine(parentDevicePath, "manufacturer"));
                var product = ReadSysfsFile(Path.Combine(parentDevicePath, "product"));

                var parts = new List<string>();
                if (!string.IsNullOrEmpty(manufacturer)) parts.Add(manufacturer);
                if (!string.IsNullOrEmpty(product)) parts.Add(product);

                return string.Join(" - ", parts);
            }

            return "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Lists the udev symlinks in /dev/serial/by-id or /dev/serial/by-path. by-path names the physical
    /// USB port, which stays stable for adapters without a serial number (e.g. CH34x) whose by-id
    /// links collide or are missing.
    /// </summary>
    private static List<object> GetSerialLinks(string linkDir)
    {
        var result = new List<object>();
        if (!Directory.Exists(linkDir))
            return result;

        try
        {
            var links = Directory.GetFiles(linkDir).OrderBy(s => s).ToList();
            var linkNames = links.Select(Path.GetFileName).ToHashSet();

            foreach (var link in links)
            {
                var linkName = Path.GetFileName(link);

                // Newer udev adds a "-usbv2-" by-path link next to the legacy "-usb-" one for the same port
                if (linkName.Contains("-usbv2-") && linkNames.Contains(linkName.Replace("-usbv2-", "-usb-")))
                    continue;

                var resolvedPath = "";
                try
                {
                    var target = new FileInfo(link).LinkTarget;
                    if (target != null)
                        resolvedPath = Path.GetFullPath(Path.Combine(linkDir, target));
                }
                catch { }

                var description = "";
                if (!string.IsNullOrEmpty(resolvedPath))
                {
                    var portDescription = GetSerialPortDescription(resolvedPath);
                    description = string.IsNullOrEmpty(portDescription)
                        ? Path.GetFileName(resolvedPath)
                        : $"{Path.GetFileName(resolvedPath)} - {portDescription}";
                }

                result.Add(new
                {
                    Id = linkName,
                    Path = $"{linkDir}/{linkName}",
                    ResolvedPort = resolvedPath,
                    Description = description
                });
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"Error enumerating {linkDir}: {ex}");
        }

        return result;
    }

    private static string ReadSysfsFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Helper method to get drivers by type
    /// </summary>
    private async Task<ApiResponse> GetDriversByType(string driverType, bool all)
    {
        try
        {
            var drivers = await INDIDriverRegistry.GetDriversAsync(driverType, all, HttpContext.CancellationToken);

            HttpContext.Response.StatusCode = 200;
            return new ApiResponse
            {
                Success = true,
                Response = drivers,
                StatusCode = 200,
                Type = "INDIDrivers"
            };
        }
        catch (Exception ex)
        {
            Logger.Error($"Unexpected error while retrieving INDI drivers: {ex}");
            HttpContext.Response.StatusCode = 500;
            return new ApiResponse
            {
                Success = false,
                Error = "An unexpected error occurred while retrieving INDI drivers",
                StatusCode = 500,
                Type = "Error"
            };
        }
    }
}
