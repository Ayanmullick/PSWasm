using System.Globalization;
using System.Text.Json;

namespace PSWasm.Commands;

internal enum JsonImportDateKind { Default, Local, Utc, Offset, String }

// Native selects date parsing and zone handling independently. Use the same timestamp shapes and
// leave ordinary strings alone. No runtime type loading or JSON metadata interpretation is needed.
// https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/Microsoft.PowerShell.Commands.Utility/commands/utility/WebCmdlet/JsonObject.cs#L157-L185
// https://github.com/JamesNK/Newtonsoft.Json/blob/4e13299d4b0ec96bd4df9954ef646bd2d1b5bf2a/Src/Newtonsoft.Json/Utilities/DateTimeUtils.cs#L192-L317
internal static class PowerShellWasmJsonDate
{
    internal static object Read(JsonElement value, JsonImportDateKind kind, ReadOnlySpan<byte> document)
    {
        var text = value.GetString()!;
        if (kind == JsonImportDateKind.String) return text;
        if (TryReadIso(text, out var clock, out var offset, out var utcMarker))
        {
            if (kind == JsonImportDateKind.Offset)
            {
                var offsetForClock = offset ?? TimeZoneInfo.Local.GetUtcOffset(clock);
                var utcTicks = clock.Ticks - offsetForClock.Ticks;
                if (utcTicks < 0 || utcTicks > DateTime.MaxValue.Ticks) return text;
                return new DateTimeOffset(clock, offsetForClock);
            }
            if (utcMarker) clock = DateTime.SpecifyKind(clock, DateTimeKind.Utc);
            else if (offset is { } zone)
            {
                var utcTicks = clock.Ticks - zone.Ticks;
                if (utcTicks >= 0 && utcTicks <= DateTime.MaxValue.Ticks)
                    clock = new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime();
                else
                {
                    // A UTC instant beyond DateTime's bounds can still have a representable local wall time.
                    var localTicks = utcTicks + TimeZoneInfo.Local.GetUtcOffset(clock).Ticks;
                    clock = new DateTime(Math.Clamp(localTicks, 0, DateTime.MaxValue.Ticks), DateTimeKind.Local);
                }
            }
        }
        else
        {
            if (!TryReadMicrosoftDate(text, value, document, out var milliseconds, out offset)) return text;
            // The native reader converts Int64 milliseconds using unchecked tick arithmetic, then validates the DateTime.
            // https://github.com/JamesNK/Newtonsoft.Json/blob/4e13299d4b0ec96bd4df9954ef646bd2d1b5bf2a/Src/Newtonsoft.Json/Utilities/DateTimeUtils.cs#L459-L533
            clock = new DateTime(unchecked(milliseconds * TimeSpan.TicksPerMillisecond + DateTime.UnixEpoch.Ticks), DateTimeKind.Utc);
            if (kind == JsonImportDateKind.Offset)
            {
                var zone = offset.GetValueOrDefault();
                return new DateTimeOffset(clock.Add(zone).Ticks, zone);
            }
            if (offset.HasValue) clock = clock.ToLocalTime();
        }
        return kind switch
        {
            JsonImportDateKind.Utc => clock.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(clock, DateTimeKind.Utc) : clock.ToUniversalTime(),
            JsonImportDateKind.Local => clock.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(clock, DateTimeKind.Local) : clock.ToLocalTime(),
            _ => clock
        };
    }

    private static bool TryReadIso(string text, out DateTime clock, out TimeSpan? offset, out bool utcMarker)
    {
        clock = default;
        offset = null;
        utcMarker = false;
        if (text.Length is < 19 or > 40 || text[10] != 'T') return false;
        // Parse the date and up to seven fractional digits before interpreting the optional zone.
        // https://github.com/JamesNK/Newtonsoft.Json/blob/4e13299d4b0ec96bd4df9954ef646bd2d1b5bf2a/Src/Newtonsoft.Json/Utilities/DateTimeParser.cs#L114-L215
        var zoneStart = 19;
        if (text.Length > 19 && text[19] == '.')
        {
            zoneStart++;
            while (zoneStart < text.Length && zoneStart < 27 && char.IsAsciiDigit(text[zoneStart])) zoneStart++;
            if (zoneStart == 20) return false;
        }
        var stamp = text[..zoneStart];
        // ISO permits 24:00:00 as midnight on the following day.
        var nextDay = stamp.AsSpan(11, 2).SequenceEqual("24");
        if (nextDay) stamp = stamp[..11] + "00" + stamp[13..];
        if (!DateTime.TryParseExact(stamp, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out clock)) return false;
        var zone = text.AsSpan(zoneStart);
        if (!zone.IsEmpty)
        {
            if (zone.Length == 1 && zone[0] is 'Z' or 'z')
            {
                offset = TimeSpan.Zero;
                utcMarker = true;
            }
            else if (zone[0] is '+' or '-')
            {
                if (zone.Length == 4 && zone[^1] == ':') zone = zone[..3];
                if (!TryReadOffset(zone, out offset)) return false;
            }
            else
            {
                // A minutes field without signed hours leaves the zone unspecified in the native reader.
                if (zone[0] == ':') zone = zone[1..];
                if (!zone.IsEmpty && (zone.Length != 2 || zone.ContainsAnyExceptInRange('0', '9'))) return false;
            }
        }
        if (nextDay)
        {
            if (clock.TimeOfDay != TimeSpan.Zero) return false;
            clock = clock.AddDays(1);
        }
        return true;
    }

    private static bool TryReadMicrosoftDate(string text, JsonElement value, ReadOnlySpan<byte> document,
        out long milliseconds, out TimeSpan? offset)
    {
        milliseconds = 0;
        offset = null;
        if (text.Length < 9 || !text.StartsWith("/Date(", StringComparison.Ordinal) || !text.EndsWith(")/", StringComparison.Ordinal))
            return false;
        var body = text.AsSpan(6, text.Length - 8);
        var tail = body[1..];
        var zoneIndex = tail.IndexOf('+');
        if (zoneIndex < 0) zoneIndex = tail.IndexOf('-');
        var millis = zoneIndex < 0 ? body : body[..(zoneIndex + 1)];
        var digits = millis[0] == '-' ? millis[1..] : millis;
        if (digits.IsEmpty || digits.Length > 19 || digits.ContainsAnyExceptInRange('0', '9') ||
            !long.TryParse(millis, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out milliseconds)) return false;
        if (zoneIndex >= 0)
        {
            var zone = tail[zoneIndex..];
            if (zone.Length < 3) return false;
            // The native offset reader compares the end of the decoded string with the zone's index in
            // its input buffer. Escaped strings start at zero in a separate character buffer.
            // https://github.com/JamesNK/Newtonsoft.Json/blob/4e13299d4b0ec96bd4df9954ef646bd2d1b5bf2a/Src/Newtonsoft.Json/Utilities/DateTimeUtils.cs#L548-L572
            var raw = System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(value);
            var readMinutes = zone.Length > 3;
            if (readMinutes && !raw.Contains((byte)'\\') && document.Overlaps(raw, out var byteIndex))
            {
                // At most four UTF-8 bytes per character; distant properties cannot include the minutes.
                readMinutes = byteIndex < 4L * zone.Length &&
                    zone.Length > 4 + System.Text.Encoding.UTF8.GetCharCount(document[..byteIndex]);
            }
            var length = readMinutes ? 5 : 3;
            if (zone.Length < length || !TryReadOffset(zone[..length], out offset, allowNegativeParts: true)) return false;
        }
        return true;
    }

    private static bool TryReadOffset(ReadOnlySpan<char> zone, out TimeSpan? offset, bool allowNegativeParts = false)
    {
        offset = null;
        if (zone.Length is not (3 or 5 or 6) || zone[0] is not ('+' or '-') ||
            !TryPart(zone.Slice(1, 2), out var hours)) return false;
        var minutes = 0;
        if (zone.Length > 3 && (zone.Length == 6 && zone[3] != ':' ||
            !TryPart(zone[^2..], out minutes))) return false;
        offset = TimeSpan.FromMinutes((hours * 60 + minutes) * (zone[0] == '+' ? 1 : -1));
        return true;

        // A legacy offset field goes through Json.NET's signed integer reader. ISO fields require two digits.
        bool TryPart(ReadOnlySpan<char> field, out int number)
        {
            number = 0;
            var style = allowNegativeParts && field[0] == '-' ? NumberStyles.AllowLeadingSign : NumberStyles.None;
            return char.IsAsciiDigit(field[1]) && int.TryParse(field, style, CultureInfo.InvariantCulture, out number);
        }
    }
}
