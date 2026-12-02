using System.Text.Json;
using WiFiGuard.Core;

namespace WiFiGuard.Windows;

public sealed class RecoveryExecutor(PowerShellRunner runner, GuardOptions options) : IRecoveryExecutor
{
    internal const string FixedScript = """
        $r = [Console]::In.ReadToEnd() | ConvertFrom-Json
        $g = [guid]$r.Guid
        $transaction = [guid]$r.Transaction
        if ($g -eq [guid]::Empty -or $transaction -eq [guid]::Empty) { throw 'Invalid identity' }
        function Target {
            $list = @(Get-NetAdapter -IncludeHidden | Where-Object { [guid]$_.InterfaceGuid -eq $g })
            if ($list.Count -ne 1) { throw 'IdentityNotUnique' }
            $a = $list[0]
            if (!$a.HardwareInterface -or [int]$a.NdisPhysicalMedium -ne 9 -or
                !([string]$a.PnPDeviceID).Equals([string]$r.Pnp,[StringComparison]::OrdinalIgnoreCase)) { throw 'IdentityChanged' }
            return $a
        }
        $success = $false; $code = 'Failed'; $unknown = $false
        try {
            $a = Target
            if ($r.Action -eq 'Restart') {
                if ([int]$a.AdminStatus -ne 1) { throw 'AlreadyDisabled' }
                Restart-NetAdapter -InputObject $a -Confirm:$false -ErrorAction Stop
            } elseif ($r.Action -eq 'EnableCleanup') {
                Enable-NetAdapter -InputObject $a -Confirm:$false -ErrorAction Stop
            } else { throw 'InvalidAction' }
            $a = Target
            $success = ([int]$a.AdminStatus -eq 1); $code = $(if ($success) {'CommandCompleted'} else {'StillDisabled'})
        } catch {
            # Free-form exception messages may include identifiers. Only emit a bounded category.
            $code = 'PowerShellError'
            try { $a = Target; $unknown = ([int]$a.AdminStatus -ne 1) } catch { $unknown = $true }
        }
        # Restart-NetAdapter cannot attest that a disabled state was not caused concurrently by a user.
        # Therefore this executor never claims cleanup ownership. Unclear cases remain locked.
        [pscustomobject]@{ Success=$success; Code=$code; StateUnknown=$unknown; OwnedDisabled=$false } | ConvertTo-Json -Compress
        """;
    public Task<CommandResult> RestartAsync(AdapterIdentity target, Guid transaction, CancellationToken cancellationToken) => Run("Restart",target,transaction,cancellationToken);
    public Task<CommandResult> EnableCleanupAsync(AdapterIdentity target, Guid transaction, CancellationToken cancellationToken) => Run("EnableCleanup",target,transaction,cancellationToken);
    private async Task<CommandResult> Run(string action, AdapterIdentity target, Guid transaction, CancellationToken cancellationToken)
    {
        var r = await runner.RunAsync(FixedScript,new { Action = action, Guid = target.InterfaceGuid,
            Pnp = target.PnpDeviceId, Transaction = transaction },options.CommandTimeoutSeconds,cancellationToken);
        if (r.TimedOut) return new(false,true,true,false,"TimedOut");
        if (r.ExitCode != 0) return new(false,false,true,false,"ProcessFailed");
        try
        {
            using var json = JsonDocument.Parse(r.Output); var x = json.RootElement;
            return new(x.GetProperty("Success").GetBoolean(),false,x.GetProperty("StateUnknown").GetBoolean(),
                x.GetProperty("OwnedDisabled").GetBoolean(),x.GetProperty("Code").GetString()!);
        }
        catch (JsonException) { return new(false,false,true,false,"InvalidResult"); }
    }
}
