using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NINA.Core.Utility;
using NINA.INDI.Catalogue;

namespace TouchNStars.Server.Models;

/// <summary>A driver as every version of the app knows it.</summary>
public class INDIDriver
{
    public string Name { get; set; }
    public string Label { get; set; }

    /// <summary>The type of the list the driver was asked for.</summary>
    public string Type { get; set; }
}

/// <summary>A driver with what PINS found out about it. Only adds to <see cref="INDIDriver"/>, which older apps read.</summary>
public class INDIDriverDetails : INDIDriver
{
    /// <summary>indiserver can start it. False only in lists asked for with <c>all=true</c>.</summary>
    public bool Installed { get; set; }
    public List<string> Models { get; set; } = new();
    public List<string> Manufacturer { get; set; } = new();

    /// <summary>Every device type the driver serves. Empty when that is not known yet: the app lists it under "other".</summary>
    public List<string> Types { get; set; } = new();

    /// <summary>A USB device is plugged in that this driver probably serves.</summary>
    public bool Detected { get; set; }
}

/// <summary>
/// The driver lists of /api/indi/{type}. The drivers come from PINS' catalogue of what is installed. ~/Documents/INDI/3rdparty.json
/// can correct a label or name a type PINS does not know; no driver needs an entry there.
/// </summary>
public static class INDIDriverRegistry
{
    private const string ExampleDriver = "indi_example";

    private static readonly string ThirdPartyFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "INDI", "3rdparty.json");

    /// <param name="all">Also the drivers that can't be started and those whose types are not known yet.</param>
    public static async Task<List<INDIDriverDetails>> GetDriversAsync(string driverType, bool all, CancellationToken token = default)
    {
        var drivers = await IndiDriverCatalogue.Instance.GetDriversAsync(token).ConfigureAwait(false);

        return Build(driverType, all, drivers, ReadCorrections(ThirdPartyFilePath), IndiDriverCatalogue.IsStartable);
    }

    internal static List<INDIDriverDetails> Build(
        string driverType,
        bool all,
        IReadOnlyList<IndiDriverEntry> catalogue,
        IReadOnlyList<INDIDriver> corrections,
        Func<string, bool> isStartable)
    {
        var correctionsByName = corrections
            .Where(c => !string.IsNullOrWhiteSpace(c.Name) && c.Name != ExampleDriver)
            .ToLookup(c => c.Name, StringComparer.Ordinal);
        var result = new List<INDIDriverDetails>();

        foreach (var entry in catalogue)
        {
            var own = correctionsByName[entry.Name].ToList();
            var types = entry.Types.ToList();

            // The daemon writes entries with a guessed type, which look like the user's own. So their type only counts
            // when INDI itself, by the driver file or the running driver, names none.
            if (entry.ConfirmedTypes.Count == 0)
            {
                types = types.Union(TypesOf(own), StringComparer.Ordinal).ToList();
            }

            result.Add(new INDIDriverDetails
            {
                Name = entry.Name,
                Label = LabelOf(own) ?? entry.Label,
                Installed = entry.State == IndiDriverState.Startable,
                Models = entry.Models.ToList(),
                Manufacturer = entry.Manufacturers.ToList(),
                Types = types,
                Detected = entry.Detected
            });
        }

        // Entries the catalogue can't find by itself: a path, arguments or a driver of a chained server
        var known = catalogue.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var own in correctionsByName.Where(group => !known.Contains(group.Key)))
        {
            result.Add(new INDIDriverDetails
            {
                Name = own.Key,
                Label = own.Select(c => c.Label).FirstOrDefault(label => !string.IsNullOrWhiteSpace(label)) ?? own.Key,
                Installed = isStartable(own.Key),
                Types = TypesOf(own).ToList()
            });
        }

        return result
            .Where(driver => all || (driver.Installed && driver.Types.Contains(driverType)))
            .Select(driver =>
            {
                driver.Type = driver.Types.Contains(driverType) ? driverType : driver.Types.FirstOrDefault();
                return driver;
            })
            .ToList();
    }

    /// <summary>
    /// Reads 3rdparty.json: { "focuser": [{ "Name", "Label", "Type" }], ... } or a flat list of such entries. The section
    /// decides over the entry's own type. A missing or broken file means no corrections.
    /// </summary>
    internal static List<INDIDriver> ReadCorrections(string file)
    {
        var corrections = new List<INDIDriver>();

        try
        {
            if (!File.Exists(file))
            {
                return corrections;
            }

            string json = File.ReadAllText(file);

            if (string.IsNullOrWhiteSpace(json))
            {
                return corrections;
            }

            switch (JToken.Parse(json))
            {
                case JObject sections:
                    foreach (var section in sections.Properties())
                    {
                        AddEntries(section.Value as JArray, section.Name, corrections);
                    }
                    break;
                case JArray entries:
                    AddEntries(entries, null, corrections);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Error($"Failed to read the INDI driver corrections '{file}': {ex.Message}");
        }

        return corrections;
    }

    private static void AddEntries(JArray entries, string section, List<INDIDriver> corrections)
    {
        foreach (var entry in entries?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            // Newer daemons mark what they found out by themselves; the catalogue knows that better
            if (entry.GetValue("Auto", StringComparison.OrdinalIgnoreCase) is JValue { Type: JTokenType.Boolean, Value: true })
            {
                continue;
            }

            corrections.Add(new INDIDriver
            {
                Name = Text(entry, "Name"),
                Label = Text(entry, "Label"),
                Type = section ?? Text(entry, "Type")
            });
        }
    }

    private static string Text(JObject entry, string name) =>
        entry.GetValue(name, StringComparison.OrdinalIgnoreCase) is JValue { Type: JTokenType.String } value ? ((string)value).Trim() : null;

    private static IEnumerable<string> TypesOf(IEnumerable<INDIDriver> corrections) => corrections
        .Select(c => c.Type?.ToLowerInvariant())
        .Where(type => IndiDeviceTypes.All.Contains(type))
        .Distinct(StringComparer.Ordinal);

    // Installs through the app left the package or program name as label ("indi-svbony"), which says less than the catalogue
    private static string LabelOf(IEnumerable<INDIDriver> corrections) => corrections
        .Select(c => c.Label)
        .FirstOrDefault(label => !string.IsNullOrWhiteSpace(label)
            && !label.StartsWith("indi-", StringComparison.OrdinalIgnoreCase)
            && !label.StartsWith("indi_", StringComparison.OrdinalIgnoreCase));
}
