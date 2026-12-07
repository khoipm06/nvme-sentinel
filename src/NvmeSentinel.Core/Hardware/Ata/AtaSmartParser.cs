using System.Text.Json;
using System.Text.RegularExpressions;
using NvmeSentinel.Core.Models;

namespace NvmeSentinel.Core.Hardware.Ata;

/// <summary>
/// Maps `smartctl -a -j` output of ATA/SATA drives (including SAT-bridged USB enclosures)
/// onto the protocol-neutral <see cref="SmartSnapshot"/>.
/// </summary>
public static class AtaSmartParser
{
    private const long Mebibyte = 1_048_576L;

    // Attribute IDs only SSD firmware assigns wear semantics to (wear leveling, life left, media wearout).
    private static readonly int[] WearAttributeIds = [177, 202, 231, 233, 169];

    private static readonly Regex SolidStateNameHint = new(
        "SSD|NAND|Wear|Lifetime|Life_Left|Program_Fail|Erase_Fail|Flash",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HostWriteName = new(
        "Total_LBAs_Written|Host_Writes|Lifetime_Writes|Total_Host_Sector_Writes|Host_Program",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HostReadName = new(
        "Total_LBAs_Read|Host_Reads|Lifetime_Reads|Total_Host_Sector_Reads",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public sealed record ParseResult(SmartSnapshot Snapshot, DriveMedia Media);

    /// <summary>Returns the first smartctl error message (for example a permission failure), if any.</summary>
    public static string? FindAccessError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("smartctl", out var ctl) ||
                !ctl.TryGetProperty("messages", out var messages) ||
                messages.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var m in messages.EnumerateArray())
            {
                if (m.TryGetProperty("severity", out var sev) && sev.GetString() == "error" &&
                    m.TryGetProperty("string", out var str))
                {
                    return str.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: treated as no diagnostic available.
        }

        return null;
    }

    public static ParseResult? Parse(string deviceId, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ata_smart_attributes", out var attrBlock) ||
                !attrBlock.TryGetProperty("table", out var table) ||
                table.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            int logicalBlock = root.TryGetProperty("logical_block_size", out var lbs) && lbs.TryGetInt32(out var lb) && lb > 0 ? lb : 512;

            var attrs = new List<AtaSmartAttribute>();
            var failingNow = false;
            foreach (var row in table.EnumerateArray())
            {
                if (!row.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id))
                {
                    continue;
                }

                var raw = row.TryGetProperty("raw", out var rawEl) ? rawEl : default;
                attrs.Add(new AtaSmartAttribute
                {
                    Id = id,
                    Name = GetString(row, "name"),
                    Value = GetInt(row, "value"),
                    Worst = GetInt(row, "worst"),
                    Threshold = GetInt(row, "thresh"),
                    Raw = raw.ValueKind == JsonValueKind.Object ? GetLong(raw, "value") : 0,
                    RawText = raw.ValueKind == JsonValueKind.Object ? GetString(raw, "string") : string.Empty
                });

                if (GetString(row, "when_failed") == "now")
                {
                    failingNow = true;
                }
            }

            var media = ClassifyMedia(root, attrs);
            var snap = new SmartSnapshot
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                DeviceId = deviceId,
                AtaAttributes = attrs
            };

            if (root.TryGetProperty("smart_status", out var status) &&
                status.TryGetProperty("passed", out var passed) &&
                passed.ValueKind == JsonValueKind.False)
            {
                failingNow = true;
            }

            // NVMe critical-warning bit 2: "NVM subsystem reliability has been degraded".
            snap.CriticalWarningFlags = failingNow ? 0x04 : 0;

            snap.PowerOnHours = root.TryGetProperty("power_on_time", out var pot) ? GetLong(pot, "hours") : AttrRaw(attrs, 9);
            snap.PowerCycles = GetLong(root, "power_cycle_count", AttrRaw(attrs, 12));
            snap.CompositeTempCelsius = ReadTemperature(root, attrs);
            if (snap.CompositeTempCelsius > 0)
            {
                snap.Sensors.Add(new SensorReading { Label = "Drive", Celsius = snap.CompositeTempCelsius });
            }

            var written = FindByName(attrs, HostWriteName) ?? FindById(attrs, 241);
            if (written is not null)
            {
                snap.TotalBytesWritten = ToBytes(written, logicalBlock);
            }

            var read = FindByName(attrs, HostReadName) ?? FindById(attrs, 242);
            if (read is not null)
            {
                snap.TotalBytesRead = ToBytes(read, logicalBlock);
            }

            if (media != DriveMedia.Rotational)
            {
                var wear = FindWearAttribute(attrs);
                if (wear is not null)
                {
                    snap.PercentUsed = Math.Clamp(100 - wear.Value, 0, 100);
                }
            }

            var spare = FindById(attrs, 232);
            if (spare is { Value: > 0 and <= 100 })
            {
                snap.AvailableSpare = spare.Value;
                snap.SpareThreshold = spare.Threshold > 0 ? spare.Threshold : 10;
            }

            snap.UnsafeShutdowns = FindById(attrs, 174)?.Raw ?? FindById(attrs, 192)?.Raw ?? 0;

            // Sectors that were remapped, are pending remap, or could not be corrected.
            snap.MediaErrors = new[] { 5, 187, 197, 198 }.Sum(id => FindById(attrs, id)?.Raw ?? 0);

            if (root.TryGetProperty("ata_smart_error_log", out var errLog) &&
                errLog.TryGetProperty("summary", out var errSummary))
            {
                snap.ErrorLogEntries = GetLong(errSummary, "count");
            }

            ApplySelfTestStatus(root, snap);
            return new ParseResult(snap, media);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static DriveMedia ClassifyMedia(JsonElement root, IReadOnlyList<AtaSmartAttribute> attrs)
    {
        // ATA IDENTIFY nominal media rotation rate: 1 = non-rotating, 0x0401..0xFFFE = RPM, 0 = not reported.
        // Cheap USB bridges frequently leave it at 0, so SSD-specific attributes decide the remaining cases.
        var rpm = GetInt(root, "rotation_rate");
        if (rpm == 1)
        {
            return DriveMedia.SolidState;
        }

        if (rpm > 1)
        {
            return DriveMedia.Rotational;
        }

        var ssdHint = attrs.Any(a => WearAttributeIds.Contains(a.Id) || a.Id == 173 ||
                                     (a.Name.Length > 0 && !a.Name.StartsWith("Unknown_Attribute", StringComparison.Ordinal) &&
                                      SolidStateNameHint.IsMatch(a.Name)));
        return ssdHint ? DriveMedia.SolidState : DriveMedia.Unknown;
    }

    private static AtaSmartAttribute? FindWearAttribute(IReadOnlyList<AtaSmartAttribute> attrs)
    {
        foreach (var id in WearAttributeIds)
        {
            var a = FindById(attrs, id);
            if (a is { Value: >= 1 and <= 100 } && !a.Name.Contains("Temp", StringComparison.OrdinalIgnoreCase))
            {
                return a;
            }
        }

        return null;
    }

    /// <summary>Converts a host-write/read counter to bytes using the unit encoded in the attribute name.</summary>
    public static long ToBytes(AtaSmartAttribute attr, int logicalBlockSize)
    {
        var n = attr.Name.ToUpperInvariant();
        long unit =
            n.Contains("32MIB") ? 32 * Mebibyte :
            n.Contains("_GIB") ? 1_073_741_824L :
            n.Contains("_MIB") ? Mebibyte :
            n.Contains("_GB") ? 1_000_000_000L :
            logicalBlockSize;
        try
        {
            return checked(attr.Raw * unit);
        }
        catch (OverflowException)
        {
            return long.MaxValue;
        }
    }

    private static double ReadTemperature(JsonElement root, IReadOnlyList<AtaSmartAttribute> attrs)
    {
        if (root.TryGetProperty("temperature", out var t) && t.TryGetProperty("current", out var cur) && cur.TryGetDouble(out var c) && c is > -40 and < 150)
        {
            return c;
        }

        // Attribute 194 packs current temperature in the low byte of the raw value.
        var a = FindById(attrs, 194);
        var low = a is null ? 0 : a.Raw & 0xFF;
        return low is > 0 and < 120 ? low : 0;
    }

    private static void ApplySelfTestStatus(JsonElement root, SmartSnapshot snap)
    {
        if (!root.TryGetProperty("ata_smart_data", out var data) ||
            !data.TryGetProperty("self_test", out var test) ||
            !test.TryGetProperty("status", out var st))
        {
            return;
        }

        var value = GetInt(st, "value");
        switch (value >> 4)
        {
            case 0:
                snap.SelfTestStatus = "success";
                break;
            case 1:
            case 2:
                snap.SelfTestStatus = "aborted";
                break;
            case 15:
                snap.SelfTestStatus = "inprogress";
                snap.SelfTestPercentRemaining = st.TryGetProperty("remaining_percent", out var rem) && rem.TryGetInt32(out var r)
                    ? r
                    : (value & 0x0F) * 10;
                break;
            default:
                snap.SelfTestStatus = "failed";
                break;
        }
    }

    private static AtaSmartAttribute? FindById(IReadOnlyList<AtaSmartAttribute> attrs, int id) => attrs.FirstOrDefault(a => a.Id == id);

    private static AtaSmartAttribute? FindByName(IReadOnlyList<AtaSmartAttribute> attrs, Regex pattern) =>
        attrs.FirstOrDefault(a => pattern.IsMatch(a.Name));

    private static long AttrRaw(IReadOnlyList<AtaSmartAttribute> attrs, int id) => FindById(attrs, id)?.Raw ?? 0;

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static int GetInt(JsonElement el, string prop, int fallback = 0) =>
        el.TryGetProperty(prop, out var v) && v.TryGetInt32(out var r) ? r : fallback;

    private static long GetLong(JsonElement el, string prop, long fallback = 0) =>
        el.TryGetProperty(prop, out var v) && v.TryGetInt64(out var r) ? r : fallback;
}
