using PSWasm.Language;

namespace PSWasm.Commands;

internal sealed class ForEachObjectCommand : IPowerShellWasmPipelineCommand
{
    private const string CommandType = "Microsoft.PowerShell.Commands.ForEachObjectCommand";

    public IPowerShellWasmPipelineProcessor CreateProcessor(PowerShellWasmCommandContext context, bool hasPipelineInput) =>
        new Processor(context, hasPipelineInput);

    public async ValueTask InvokeAsync(PowerShellWasmCommandContext context, CancellationToken cancellationToken)
    {
        var processor = new Processor(context, context.PipelineInput.Count > 0);
        await processor.BeginAsync(cancellationToken);
        foreach (var record in context.PipelineInput) await processor.ProcessAsync(record, cancellationToken);
        await processor.CompleteAsync(cancellationToken);
    }

    // Behavioral guidance: one Begin/Process/End invocation, with each emitted record delivered before processing resumes.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InternalCommands.cs
    private sealed class Processor : IPowerShellWasmPipelineProcessor
    {
        private readonly PowerShellWasmCommandContext _context;
        private readonly bool _hasPipelineInput;
        private readonly PowerShellWasmScriptBlock? _begin, _end;
        private readonly IReadOnlyList<PowerShellWasmScriptBlock> _process;
        private readonly string? _memberName;
        private readonly IReadOnlyList<object?> _memberArguments;

        public Processor(PowerShellWasmCommandContext context, bool hasPipelineInput)
        {
            _context = context;
            _hasPipelineInput = hasPipelineInput;
            if (!BindsMember(context))
            {
                (_begin, _process, _end) = GetScriptBlockBinding(context);
                _memberArguments = [];
                return;
            }
            _process = [];
            var positionalName = !context.Parameters.ContainsKey("MemberName");
            if (positionalName && context.Arguments.Count == 0) throw Missing(context, "MemberName");
            var consumed = positionalName ? 1 : 0;
            if (context.Parameters.ContainsKey("ArgumentList") && context.Arguments.Count > consumed)
                throw ExtraArgument(context, context.Arguments[consumed]);
            _memberName = GetMemberName(context);
            if (string.IsNullOrEmpty(_memberName))
                throw context.ExecutionContext.CreateCmdletException("ForEach-Object", CommandType, "ParameterBindingValidationException",
                    "ParameterArgumentValidationError", "InvalidData", "Cannot validate argument on parameter 'MemberName'. " +
                    "The argument is null or empty. Provide an argument that is not null or empty, and then try the command again.");
            _memberArguments = GetMemberArguments(context);
        }

        public async ValueTask BeginAsync(CancellationToken cancellationToken)
        {
            if (_begin is not null) await _begin.InvokeOutputAsync(PowerShellWasmOutput.NoOutput, NoPipelineVariables,
                cancellationToken, PowerShellWasmScriptBlockInvocation.ForEachBeginEnd);
        }

        public async ValueTask ProcessAsync(object? record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_hasPipelineInput && _context.Parameters.ContainsKey("InputObject"))
            {
                await _context.ExecutionContext.WritePipelineBindingErrorAsync("InputObjectNotBound," + CommandType,
                    "ParameterBindingException", "The input object cannot be bound to any parameters for the command either because the command does not take pipeline input " +
                    "or the input and its properties do not match any of the parameters that take pipeline input.",
                    PowerShellWasmPipelineValue.Unwrap(record), cancellationToken);
                return;
            }

            var item = new PowerShellWasmPipelineInputItem(
                PowerShellWasmPipelineValue.Unwrap(record), PowerShellWasmPipelineValue.GetVariables(record));
            foreach (var process in _process)
                await process.InvokeOutputAsync(item.Value, item.Variables, cancellationToken);
            if (_memberName is not null)
                await WriteMemberOutputAsync(_context, item, _memberName, _memberArguments, cancellationToken);
        }

        public async ValueTask CompleteAsync(CancellationToken cancellationToken)
        {
            // A bound InputObject is one record, even when null or an array. Omission retains the no-input sentinel.
            // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InternalCommands.cs#L80-L90
            if (!_hasPipelineInput)
                await ProcessAsync(_context.Parameters.TryGetValue("InputObject", out var value)
                    ? PowerShellWasmOutput.AsNull(value) : PowerShellWasmOutput.NoOutput, cancellationToken);
            if (_end is not null) await _end.InvokeOutputAsync(PowerShellWasmOutput.NoOutput, NoPipelineVariables,
                cancellationToken, PowerShellWasmScriptBlockInvocation.ForEachBeginEnd);
        }
    }

    private static Exception BindingError(PowerShellWasmCommandContext context, string id, string message) =>
        context.ExecutionContext.CreateCmdletException("ForEach-Object", CommandType, "ParameterBindingException",
            id, "InvalidArgument", message);

    private static Exception Missing(PowerShellWasmCommandContext context, string parameter) =>
        BindingError(context, "MissingMandatoryParameter",
            $"Cannot process command because of one or more missing mandatory parameters: {parameter}.");

    private static Exception ExtraArgument(PowerShellWasmCommandContext context, object? value) =>
        BindingError(context, "PositionalParameterNotFound",
            $"A positional parameter cannot be found that accepts argument '{PowerShellWasmOutput.AsNull(value) ?? "$null"}'.");

    private static bool BindsMember(PowerShellWasmCommandContext context)
    {
        var p = context.Parameters;
        var blocks = p.ContainsKey("Process") || p.ContainsKey("Begin") || p.ContainsKey("End") || p.ContainsKey("RemainingScripts");
        if (p.GetValueOrDefault("MemberName") is System.Collections.IList names)
            throw InvalidCollection(context, "MemberName", names, "System.String");
        if (blocks) return false;
        if (p.ContainsKey("MemberName") || p.ContainsKey("ArgumentList")) return true;
        return context.Arguments.Count > 0 &&
            PowerShellWasmOutput.AsNull(context.Arguments[0]) is not (null or PowerShellWasmScriptBlock or System.Collections.IList);
    }

    private static Exception InvalidCollection(PowerShellWasmCommandContext context, string name, object value, string target) =>
        BindingError(context, "CannotConvertArgument",
            $"Cannot convert '{value.GetType()}' to the type '{target}' required by parameter '{name}'. Specified method is not supported.");

    // ForEachObjectCommand binds named parameters before positional arguments. A null callback reserves
    // a slot, whereas an empty array contributes no slots. Select begin/end roles before skipping nulls.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InternalCommands.cs#L96-L188
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InternalCommands.cs#L919-L1006
    private static (
        PowerShellWasmScriptBlock? Begin,
        IReadOnlyList<PowerShellWasmScriptBlock> Process,
        PowerShellWasmScriptBlock? End) GetScriptBlockBinding(PowerShellWasmCommandContext context)
    {
        var p = context.Parameters;
        var scripts = new List<PowerShellWasmScriptBlock?>();
        PowerShellWasmScriptBlock? end = null;
        foreach (var (name, value) in p)
        {
            switch (name)
            {
                case "Begin": scripts.Insert(0, AsBlock(name, value)); break;
                case "End": end = AsBlock(name, value); break;
                case "Process":
                case "RemainingScripts": Append(name, value); break;
            }
        }

        // Native binding converts named values before it rejects incompatible parameter sets.
        if (p.ContainsKey("MemberName") || p.ContainsKey("ArgumentList"))
            throw BindingError(context, "AmbiguousParameterSet", PowerShellWasmAstExecutor.AmbiguousSetMessage);

        var args = context.Arguments;
        var index = 0;
        if (!p.ContainsKey("Process"))
        {
            if (args.Count == 0) throw Missing(context, "Process");
            Append("Process", args[index++]);
        }
        if (index < args.Count && p.ContainsKey("RemainingScripts")) throw ExtraArgument(context, args[index]);
        while (index < args.Count) Append("RemainingScripts", args[index++]);

        var first = scripts.Count > 1 ? 1 : 0;
        var last = scripts.Count;
        if (last > 2 && !p.ContainsKey("End")) end = scripts[--last];
        var process = new List<PowerShellWasmScriptBlock>(last - first);
        for (var i = first; i < last; i++)
            if (scripts[i] is { } callback) process.Add(callback);
        return (first == 0 ? null : scripts[0], process, end);

        void Append(string name, object? value)
        {
            if (value is System.Collections.IList items)
            {
                foreach (var item in items) scripts.Add(AsBlock(name, item));
            }
            else scripts.Add(AsBlock(name, value));
        }

        PowerShellWasmScriptBlock? AsBlock(string name, object? value)
        {
            value = PowerShellWasmOutput.AsNull(value);
            if (value is null or PowerShellWasmScriptBlock) return (PowerShellWasmScriptBlock?)value;
            const string target = "System.Management.Automation.ScriptBlock";
            if (value is System.Collections.IList) throw InvalidCollection(context, name, value, target);
            var source = PowerShellWasmDotNetBridge.GetKnownRuntimeTypeName(value) ?? value.GetType().FullName;
            throw BindingError(context, "CannotConvertArgumentNoMessage",
                $"Cannot bind parameter '{name}'. Cannot convert the \"{value}\" value of type \"{source}\" to type \"{target}\".");
        }
    }

    private static string? GetMemberName(PowerShellWasmCommandContext context)
    {
        if (context.Parameters.TryGetValue("MemberName", out var memberName))
        {
            return PowerShellWasmCommandUtilities.ToInvariantString(memberName);
        }

        return context.Arguments.Count == 0 ? null : PowerShellWasmCommandUtilities.ToInvariantString(context.Arguments[0]);
    }

    private static IReadOnlyList<object?> GetMemberArguments(PowerShellWasmCommandContext context)
    {
        if (context.Parameters.TryGetValue("ArgumentList", out var argumentList))
            return argumentList is null ? [] : PowerShellWasmCommandUtilities.EnumerateInput([argumentList]).ToArray();
        var args = context.Arguments.Skip(context.Parameters.ContainsKey("MemberName") ? 0 : 1).ToArray();
        return args.Length == 1 && args[0] is System.Collections.IList
            ? PowerShellWasmCommandUtilities.EnumerateInput(args).ToArray() : args;
    }

    // Native resolution tries a literal dictionary key before matching members. With arguments,
    // only methods participate. The browser can discover only exposed data and allowlisted methods.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InternalCommands.cs#L678-L722
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InternalCommands.cs#L1011-L1082
    private static string[] MatchMembers(object target, object? input, string pattern, bool methodsOnly)
    {
        var methods = PowerShellWasmDotNetBridge.MatchInstanceMethods(target, pattern);
        if (methodsOnly) return methods.ToArray();
        var names = target is IReadOnlyDictionary<string, object?> fields ? fields.Keys
            : PowerShellWasmCommandUtilities.GetAdaptedPropertyNames(target);
        if (input is PowerShellWasmNoteProperties view) names = view.Notes.Keys.Concat(names);
        return names.Where(name => PowerShellWasmWildcardPattern.IsMatch(name, pattern, caseSensitive: false) &&
                (PowerShellWasmCommandUtilities.TryGetMemberValue(input, name, out _) ||
                 PowerShellWasmCommandUtilities.TryGetAdaptedProperty(target, name, out _)))
            .Concat(methods).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static async ValueTask WriteMemberOutputAsync(
        PowerShellWasmCommandContext context,
        PowerShellWasmPipelineInputItem item,
        string memberName,
        IReadOnlyList<object?> arguments, CancellationToken cancellationToken)
    {
        var target = PowerShellWasmNoteProperties.Base(PowerShellWasmOutput.AsNull(item.Value));
        var execution = context.ExecutionContext;
        var methodsOnly = arguments.Count != 0;
        if (!methodsOnly && target is System.Collections.IDictionary map && target is not IReadOnlyDictionary<string, object?> &&
            map.Contains(memberName))
        {
            await WriteMemberValueAsync(context, map[memberName], item.Variables, cancellationToken);
            return;
        }
        if (target is not null && PowerShellWasmWildcardPattern.ContainsWildcardCharacters(memberName))
        {
            string[] matches;
            try { matches = MatchMembers(target, item.Value, memberName, methodsOnly); }
            catch (PowerShellWasmWildcardPattern.InvalidPatternException error)
            {
                throw execution.CreateCmdletException("ForEach-Object", CommandType, "WildcardPatternException",
                    "RuntimeException", "NotSpecified", error.Message);
            }
            if (matches.Length > 1)
            {
                var kind = methodsOnly ? "methods" : "members";
                var code = methodsOnly ? "AmbiguousMethodName" : "AmbiguousPropertyOrMethodName";
                await execution.WriteCommandErrorAsync(code + "," + CommandType, "PSArgumentException",
                    $"Input name \"{memberName}\" is ambiguous. It can be resolved to multiple matched {kind}. Possible matches include: {string.Join(' ', matches)}.",
                    "InvalidArgument", "ForEach-Object", item.Value, cancellationToken, wrappedInput: true);
                return;
            }
            if (matches.Length == 1) memberName = matches[0];
        }
        if (!methodsOnly && target is not null &&
            (PowerShellWasmCommandUtilities.TryGetMemberValue(item.Value, memberName, out var memberValue) ||
             PowerShellWasmCommandUtilities.TryGetAdaptedProperty(target, memberName, out memberValue)))
        {
            await WriteMemberValueAsync(context, memberValue, item.Variables, cancellationToken);
            return;
        }

        if (target is not null && PowerShellWasmDotNetBridge.TryGetInstanceMember(target, memberName, out var method) &&
            method is PowerShellWasmDotNetMethod)
        {
            object? result;
            try { PowerShellWasmDotNetBridge.TryInvoke(method, arguments, out result, execution, viaForEach: true); }
            catch (InvalidOperationException error) when (PowerShellWasmExceptionTypes.DisplayType(error) is
                PowerShellWasmExceptionTypes.MethodInvocation or "System.Management.Automation.MethodException")
            {
                await execution.WriteMemberErrorAsync(error, target, cancellationToken);
                return;
            }
            // Downstream failures, including an early stop, belong to the consuming command.
            await WriteMemberValueAsync(context, result, item.Variables, cancellationToken);
            return;
        }

        // A missing property or null input emits one null. Arguments require an actual allowlisted method.
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InternalCommands.cs#L640-L675
        // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InternalCommands.cs#L1037-L1045
        if (arguments.Count == 0)
        {
            await context.ExecutionContext.WriteOutputAsync(PowerShellWasmPipelineValue.Wrap(null, item.Variables), cancellationToken);
            return;
        }
        var id = target is null ? "InvokeMethodOnNull" : "MethodNotFound";
        var message = target is null ? "You cannot call a method on a null-valued expression."
            : $"Input name \"{memberName}\" cannot be resolved to a method.";
        await context.ExecutionContext.WriteCommandErrorAsync(id + "," + CommandType, "PSArgumentException", message,
            "InvalidArgument", "ForEach-Object", target, cancellationToken, wrappedInput: true);
    }

    // Behavioral guidance: ForEach-Object unrolls member results once; script-block results are already emitted records.
    // https://github.com/PowerShell/PowerShell/blob/411d5fee10110d9881a909804f9d4eb1a06052ea/src/System.Management.Automation/engine/InternalCommands.cs#L1150-L1165
    private static async ValueTask WriteMemberValueAsync(
        PowerShellWasmCommandContext context, object? value, IReadOnlyDictionary<string, object?> variables, CancellationToken cancellationToken)
    {
        foreach (var output in PowerShellWasmOutput.Enumerate(value))
        {
            await context.ExecutionContext.WriteOutputAsync(PowerShellWasmPipelineValue.Wrap(output, variables), cancellationToken);
        }
    }

    private static readonly IReadOnlyDictionary<string, object?> NoPipelineVariables =
        new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
}
