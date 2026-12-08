using System.Globalization;
using System.Runtime.ExceptionServices;

namespace PSWasm.Language;

// Preserve the parsed script and its original body text for ValidateScript's validation error.
// https://github.com/PowerShell/PowerShell/blob/16ac95d24d87c61a5d8300dae2d0619db06c555c/src/System.Management.Automation/engine/Attributes.cs
internal sealed record ParameterScriptValidation(ScriptBlockExpressionAst Script, string ErrorMessage) : ParameterValidationRule
{
    internal override string? ValidateElement(object element) =>
        throw new InvalidOperationException("A script validation predicate requires an active PowerShell execution.");
}

internal sealed partial class PowerShellWasmAstExecutor
{
    private readonly record struct ValidationFailure(string Message, Exception? Cause = null);

    internal async ValueTask<string?> CheckValidationAsync(ParameterValidationRule rule, object? value, CancellationToken token)
    {
        var failure = await CheckValidationRuleAsync(rule, value, token);
        if (failure?.Cause is { } cause) ExceptionDispatchInfo.Capture(cause).Throw();
        return failure?.Message;
    }

    private async ValueTask<ValidationFailure?> ParameterValidationErrorAsync(ParameterDeclarationAst parameter, object? value,
        CancellationToken token)
    {
        foreach (var rule in parameter.ValidationRules)
            if (await CheckValidationRuleAsync(rule, value, token) is { } failure)
                return failure with { Message = $"Cannot validate argument on parameter '{parameter.Name}'. {failure.Message}" };
        return null;
    }

    private async ValueTask<ValidationFailure?> CheckValidationRuleAsync(ParameterValidationRule rule, object? value,
        CancellationToken token)
    {
        if (rule is not ParameterScriptValidation script)
        {
            try { return rule.Validate(value) is { } detail ? new(detail) : null; }
            catch (FormatException error) { return FormatFailure(error); }
            catch (InvalidOperationException error) { return new(error.Message, error); }
        }
        if (PowerShellWasmOutput.AsNull(value) is null) return new(ParameterValidationRule.NullValueMessage);

        // ValidateScriptAttribute invokes once per element, in a child scope with $_ set to the element. The
        // whole success output determines truth; diagnostics continue to the caller's external stream.
        var predicate = CreateScriptBlock(script.Script);
        foreach (var item in Enumerate(value))
        {
            token.ThrowIfCancellationRequested();
            if (PowerShellWasmOutput.AsNull(item) is not { } element) return new(ParameterValidationRule.NullElementMessage);
            try
            {
                var result = await predicate.InvokeCallbackAsync(element, [], null, PowerShellWasmScriptBlockInvocation.Validation, token);
                if (ToBoolean(ToCapturedExpressionValue(result))) continue;
                var format = string.IsNullOrEmpty(script.ErrorMessage)
                    ? "The \"{1}\" validation script for the argument with value \"{0}\" did not return a result of True. Determine why the validation script failed, and then try the command again."
                    : script.ErrorMessage;
                return new(string.Format(CultureInfo.CurrentCulture, format, element, predicate));
            }
            catch (FormatException error) { return FormatFailure(error); }
            catch (Exception error) when (error is not OperationCanceledException and not ControlFlowException)
            {
                return new(error.Message, error);
            }
        }
        return null;
    }

    private static ValidationFailure FormatFailure(FormatException error)
    {
        var message = FormatErrorMessage(error.Message);
        return new(message, message == error.Message ? error : new FormatException(message, error));
    }
}
