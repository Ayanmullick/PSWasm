using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Host;
using System.Security;

namespace PSWasm.LanguageParity;

public sealed record NativeRecord(string Stream, string Text);

public sealed class NativeRecordHost : PSHost
{
    private readonly List<NativeRecord> records = new();
    private readonly RecordUI ui;

    private NativeRecordHost() => ui = new RecordUI(records);

    public static List<NativeRecord> Capture(string script)
    {
        var host = new NativeRecordHost();
        using var shell = PowerShell.Create();
        using var output = new PSDataCollection<PSObject>();
        host.Observe("Output", output, value => LanguagePrimitives.ConvertTo<string>(value));
        host.Observe("Error", shell.Streams.Error, value => value.ToString());
        host.Observe("Warning", shell.Streams.Warning, value => value.Message);
        host.Observe("Verbose", shell.Streams.Verbose, value => value.Message);
        host.Observe("Debug", shell.Streams.Debug, value => value.Message);

        shell.AddScript(script, useLocalScope: false);
        shell.Invoke<PSObject, PSObject>(null, output, new PSInvocationSettings { Host = host });
        if (shell.InvocationStateInfo.State != PSInvocationState.Completed)
            throw shell.InvocationStateInfo.Reason ?? new InvalidOperationException(shell.InvocationStateInfo.State.ToString());
        return host.records;
    }

    private void Observe<T>(string stream, PSDataCollection<T> data, Func<T, string> text) =>
        data.DataAdded += (_, e) => records.Add(new NativeRecord(stream, text(data[e.Index])));

    public override string Name => nameof(NativeRecordHost);
    public override Version Version { get; } = new Version(1, 0);
    public override Guid InstanceId { get; } = Guid.NewGuid();
    public override PSHostUserInterface UI => ui;
    public override CultureInfo CurrentCulture => CultureInfo.CurrentCulture;
    public override CultureInfo CurrentUICulture => CultureInfo.CurrentUICulture;
    public override void SetShouldExit(int exitCode) => throw new NotSupportedException();
    public override void EnterNestedPrompt() => throw new NotSupportedException();
    public override void ExitNestedPrompt() => throw new NotSupportedException();
    public override void NotifyBeginApplication() { }
    public override void NotifyEndApplication() { }

    private sealed class RecordUI : PSHostUserInterface
    {
        private readonly List<NativeRecord> records;
        internal RecordUI(List<NativeRecord> records) => this.records = records;

        // The SDK information collection includes silently written data. Ordinary host writes are the visible messages.
        public override void Write(string value) => records.Add(new NativeRecord("Information", value));
        public override void Write(ConsoleColor foreground, ConsoleColor background, string value) => Write(value);
        public override void WriteLine(string value) => Write(value);
        public override void WriteLine(ConsoleColor foreground, ConsoleColor background, string value) => Write(value);
        public override void WriteLine() { }

        public override PSHostRawUserInterface RawUI => null;
        public override void WriteWarningLine(string value) { }
        public override void WriteVerboseLine(string value) { }
        public override void WriteDebugLine(string value) { }
        public override void WriteErrorLine(string value) { }
        public override void WriteProgress(long sourceId, ProgressRecord record) { }
        public override string ReadLine() => throw new NotSupportedException();
        public override SecureString ReadLineAsSecureString() => throw new NotSupportedException();
        // No values can be supplied interactively. The native binder reports its usual MissingMandatoryParameter.
        // https://github.com/PowerShell/PowerShell/blob/v7.6.10/src/System.Management.Automation/engine/CmdletParameterBinderController.cs#L2704-L2721
        public override Dictionary<string, PSObject> Prompt(string caption, string message, Collection<FieldDescription> fields) => new();
        public override PSCredential PromptForCredential(string caption, string message, string user, string target) =>
            throw new NotSupportedException();
        public override PSCredential PromptForCredential(string caption, string message, string user, string target,
            PSCredentialTypes types, PSCredentialUIOptions options) => throw new NotSupportedException();
        public override int PromptForChoice(string caption, string message, Collection<ChoiceDescription> choices, int defaultChoice) =>
            throw new NotSupportedException();
    }
}
