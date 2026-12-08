using System.Collections;
using System.Globalization;

namespace PSWasm;

internal enum PowerShellWasmActionPreference { SilentlyContinue, Stop, Continue, Inquire, Ignore, Suspend, Break }

internal sealed class PowerShellWasmCommonParameters
{
    internal const string ActionPreferenceType = "System.Management.Automation.ActionPreference";
    private static readonly string[] ActionNames = Enum.GetNames<PowerShellWasmActionPreference>();
    private readonly IReadOnlyDictionary<string, object?> _parameters;
    private readonly Dictionary<string, object?> _preferenceOverrides = new(StringComparer.OrdinalIgnoreCase);

    private PowerShellWasmCommonParameters(IReadOnlyDictionary<string, object?> parameters)
    {
        _parameters = parameters;
        AddSwitchPreference("Debug", "db", "DebugPreference");
        AddSwitchPreference("Verbose", "vb", "VerbosePreference");
        AddActionPreference("ErrorAction", "ea", "ErrorActionPreference");
        AddActionPreference("InformationAction", "infa", "InformationPreference");
        AddActionPreference("ProgressAction", "proga", "ProgressPreference");
        AddActionPreference("WarningAction", "wa", "WarningPreference");

        if (TryGetValue("WhatIf", "wi", out var whatIf))
        {
            _preferenceOverrides["WhatIfPreference"] = ToBoolean(whatIf);
        }
    }

    public static PowerShellWasmCommonParameters From(IReadOnlyDictionary<string, object?> parameters) =>
        new(parameters);

    public IDisposable Apply(PowerShellWasmExecutionContext executionContext) =>
        executionContext.WithTemporaryVariables(_preferenceOverrides);

    public async ValueTask<Invocation> CreateInvocationAsync(PowerShellWasmExecutionContext context, CancellationToken token)
    {
        var caller = context.CaptureActivation();
        var output = await CreateCaptureAsync("OutVariable", "ov");
        var errors = await CreateCaptureAsync("ErrorVariable", "ev");
        var information = await CreateCaptureAsync("InformationVariable", "iv");
        var warnings = await CreateCaptureAsync("WarningVariable", "wv");
        TryGetValue("PipelineVariable", "pv", out var target);
        var pipelineVariable = Convert.ToString(target, CultureInfo.InvariantCulture)?.TrimStart('+');
        return new Invocation(context, caller, output, errors, information, warnings, pipelineVariable);

        async ValueTask<IList?> CreateCaptureAsync(string name, string alias)
        {
            if (!TryGetValue(name, alias, out var variable)) return null;
            var variableName = Convert.ToString(variable, CultureInfo.InvariantCulture) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(variableName)) return null;
            var append = variableName.StartsWith('+');
            if (append) variableName = variableName[1..];
            var existing = append ? context.GetRawVariable(variableName) : null;
            // SetupVariable reuses an append target's mutable IList. Assigning the capture list invokes the
            // variable's retained validators on its initial contents before individual records are appended.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCommandRuntime.cs#L2551-L2604
            IList values;
            if (existing is IList list && !list.IsFixedSize)
            {
                values = list;
            }
            else
            {
                var collected = new ArrayList();
                if (existing is IList fixedList)
                    collected.AddRange(fixedList);
                else if (existing is not null)
                    foreach (var item in PowerShellWasmOutput.Enumerate(existing)) collected.Add(item);
                values = collected;
            }
            await context.SetCaptureVariableAsync(caller, variableName, values, token);
            return values;
        }
    }

    // LanguagePrimitives converts named/numeric enum arguments first, then tries an unambiguous name prefix.
    // The CommonParameters property setter independently rejects null and the reserved Suspend value.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/LanguagePrimitives.cs#L3579-L3686
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/CommonCommandParameters.cs#L74-L150
    internal PowerShellWasmActionPreference BindActionPreference(string name, object? value, Func<string, string, Exception> error)
    {
        var preference = BindEnum<PowerShellWasmActionPreference>(name, value, ActionPreferenceType, ActionNames, error);
        if (preference == PowerShellWasmActionPreference.Suspend)
            throw error("ParameterBindingFailed", $"Cannot bind parameter '{name}' to the target. Exception setting \"{name}\": " +
                "\"The Suspend ActionPreference value is reserved for future use and is not supported at this time. " +
                "For more information about preference variables, see the Help topic, \"about_Preference_Variables.\"\"");
        var preferenceName = name == "ErrorAction" ? "ErrorActionPreference" : name[..^"Action".Length] + "Preference";
        _preferenceOverrides[preferenceName] = preference;
        return preference;

    }

    internal static T BindEnum<T>(string name, object? value, string typeName, string[] names, Func<string, string, Exception> error)
        where T : struct, Enum
    {
        var invalidValues = "due to enumeration values that are not valid. Specify one of the following enumeration values and try again. " +
            $"The possible enumeration values are \"{string.Join(",", names)}\".";
        if (value is null) throw error("ParameterBindingFailed", $"Cannot bind parameter '{name}' to the target. Exception setting \"{name}\": " +
            $"\"Cannot convert null to type \"{typeName}\" {invalidValues}\"");
        return value is IList values
            ? ConvertScalar(string.Join(",", values.Cast<object?>().Select(item => item is string text ? text : ConvertScalar(item).ToString())))
            : ConvertScalar(value);

        T ConvertScalar(object? item)
        {
            if (item is null) throw error("CannotConvertArgumentNoMessage", $"Cannot bind parameter '{name}'. Cannot convert null to type \"{typeName}\" {invalidValues}");
            var text = Convert.ToString(item, CultureInfo.InvariantCulture) ?? "";
            var conversion = $"Cannot bind parameter '{name}'. Cannot convert value \"{text}\" to type \"{typeName}\"";
            Exception ConversionError(string detail) => error("CannotConvertArgumentNoMessage", $"{conversion}. Error: \"{detail}\"");
            if (item is bool) throw ConversionError($"Invalid cast from 'System.Boolean' to '{typeName}'.");
            if (Enum.TryParse<T>(text, true, out var parsed))
            {
                if (Enum.IsDefined(parsed)) return parsed;
                throw error("CannotConvertArgumentNoMessage", $"{conversion} {invalidValues}");
            }
            var matches = names.Where(n => n.StartsWith(text, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 1) return Enum.Parse<T>(matches[0]);
            if (matches.Length > 1) throw ConversionError($"The identifier name {text} cannot be processed because it is either too similar or identical " +
                $"to the following enumerator names: {string.Join(", ", matches)}. Use a more specific identifier name.");
            throw ConversionError($"Unable to match the identifier name {text} to a valid enumerator name. " +
                $"Specify one of the following enumerator names and try again:{Environment.NewLine}{string.Join(", ", names)}");
        }
    }

    internal sealed class Invocation(PowerShellWasmExecutionContext context, PowerShellWasmExecutionContext.Activation caller,
        IList? output, IList? errors, IList? information, IList? warnings, string? pipelineVariable) : IAsyncDisposable
    {
        private readonly PowerShellWasmExecutionContext.PipelineVariable? _pipelineSlot = string.IsNullOrWhiteSpace(pipelineVariable)
            ? null : context.OpenPipelineVariable(caller, pipelineVariable);

        // Common diagnostic variables observe nested writes even when the command redirects the record to $null.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/MshCommandRuntime.cs#L716-L725
        internal void ObserveDiagnostic(string stream, object? value)
        {
            if (stream.Equals("Error", StringComparison.OrdinalIgnoreCase)) errors?.Add(value);
            else if (stream.Equals("Warning", StringComparison.OrdinalIgnoreCase)) warnings?.Add(value);
            else if (stream.Equals("Information", StringComparison.OrdinalIgnoreCase)) information?.Add(value);
        }

        internal ValueTask ObserveOutputAsync(object? record, CancellationToken token)
        {
            if (PowerShellWasmExecutionContext.IsStreamRecord(record)) return ValueTask.CompletedTask;

            // Native Pipe.Add collects OutVariable and updates PipelineVariable before delivering the success record.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/Pipe.cs#L393-L425
            var value = PowerShellWasmPipelineValue.Unwrap(record);
            output?.Add(value);
            return _pipelineSlot?.WriteAsync(value, token) ?? ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => _pipelineSlot?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private void AddSwitchPreference(string name, string alias, string preferenceName)
    {
        if (TryGetValue(name, alias, out var value))
        {
            _preferenceOverrides[preferenceName] = ToBoolean(value) ? "Continue" : "SilentlyContinue";
        }
    }

    private void AddActionPreference(string name, string alias, string preferenceName)
    {
        if (TryGetValue(name, alias, out var value))
        {
            _preferenceOverrides[preferenceName] = NormalizeActionPreference(value);
        }
    }

    private bool TryGetValue(string name, string alias, out object? value) =>
        _parameters.TryGetValue(name, out value) || _parameters.TryGetValue(alias, out value);

    private static string NormalizeActionPreference(object? value)
    {
        if (value is null or true)
        {
            return "Continue";
        }

        if (value is int intValue)
        {
            return intValue switch
            {
                0 => "SilentlyContinue",
                1 => "Stop",
                2 => "Continue",
                3 => "Inquire",
                4 => "Ignore",
                5 => "Suspend",
                6 => "Break",
                _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "Continue"
            };
        }

        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "Continue";
    }

    private static bool ToBoolean(object? value) =>
        value switch
        {
            null => true,
            bool boolValue => boolValue,
            Language.PowerShellWasmSwitchParameter flag => flag.IsPresent,
            byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal =>
                Convert.ToDouble(value, CultureInfo.InvariantCulture) != 0,
            System.Numerics.BigInteger number => !number.IsZero,
            string stringValue when bool.TryParse(stringValue, out var parsed) => parsed,
            string stringValue => stringValue.Length > 0,
            _ => true
        };
}
