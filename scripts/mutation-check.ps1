# Breaks one rule at a time, in a temporary copy, and checks that the tests notice.
# Usage: powershell -ExecutionPolicy Bypass -File scripts\mutation-check.ps1
# Leaves out the tests that need PostgreSQL, separate processes or HTTP, so that it takes minutes and not an hour.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) "flakeid-mutants-$PID"
$generator = 'src\FlakeId.Core\FlakeGenerator.cs'
$store = 'src\FlakeId.Leasing\SqlLeaseStore.cs'
$node = 'src\FlakeId.Leasing\FlakeNode.cs'

$mutants = @(
    @{ Name = 'Claim with a plain write instead of compare-and-swap'; File = $generator
       Old = 'var found = Interlocked.CompareExchange(ref _state, start + count, expected);'
       New = 'var found = expected; Volatile.Write(ref _state, start + count);' }
    @{ Name = 'Follow the clock even when it goes back'; File = $generator
       Old = 'while (Math.Max(expected, now << Layout.SequenceBits) is var start && start < end)'
       New = 'while ((now > expected >> Layout.SequenceBits || now < (expected >> Layout.SequenceBits) - 1 ? now << Layout.SequenceBits : expected) is var start && start < end)' }
    @{ Name = 'No limit on how far IDs run ahead of the clock'; File = $generator
       Old = 'Math.Min(leadLimit, leaseLimit) << Layout.SequenceBits;'; New = 'leaseLimit << Layout.SequenceBits;' }
    @{ Name = 'IDs may pass the end of the lease'; File = $generator
       Old = 'Math.Min(leadLimit, leaseLimit) << Layout.SequenceBits;'; New = 'leadLimit << Layout.SequenceBits;' }
    @{ Name = 'The deadline is not checked'; File = $generator
       Old = 'if (_clock.GetTimestamp() >= Volatile.Read(ref _deadline))'; New = 'if (_clock.GetTimestamp() < 0)' }
    @{ Name = 'Close reads the state without blocking swaps in progress'; File = $generator
       Old = 'var next = Interlocked.Or(ref _state, ClosedBit) & ~ClosedBit;'
       New = 'var next = Volatile.Read(ref _state) & ~ClosedBit; Thread.Yield(); Interlocked.Or(ref _state, ClosedBit);' }
    @{ Name = 'Refuse on the strength of an old clock reading'; File = $generator
       Old = 'if (expected != state)'; New = 'state = expected; if (false)' }
    @{ Name = 'A live number can be taken'; File = $store
       Old = 'WHERE free_at_ms <= {_now} AND node BETWEEN'; New = 'WHERE node BETWEEN' }
    @{ Name = 'The new holder is not told where the old one ended'; File = $store
       Old = 'from_ms = free_at_ms, free_at_ms ='; New = 'from_ms = 0, free_at_ms =' }
    @{ Name = 'Anybody can renew'; File = $store
       Old = "WHERE node = @node AND fence = @fence`n            RETURNING free_at_ms"; New = "WHERE node = @node AND @fence > 0`n            RETURNING free_at_ms" }
    @{ Name = 'Renewing with an earlier clock lowers the mark'; File = $store
       Old = 'UPDATE flake_nodes SET free_at_ms = {_greatest}(free_at_ms, {_now} + @duration)'
       New = 'UPDATE flake_nodes SET free_at_ms = {_now} + @duration' }
    @{ Name = 'A release leaves the fence as it is'; File = $store
       Old = 'SET fence = fence + 1, owner = NULL'; New = 'SET owner = NULL' }
    @{ Name = 'A release reports the time by the clock, not the last ID'; File = $node
       Old = 'var nextUnused = held.Generator.Close();'
       New = 'held.Generator.Close(); var nextUnused = _clock.GetUtcNow().ToUnixTimeMilliseconds();' }
    @{ Name = 'The lease is counted from the answer, with no margin'; File = $node
       Old = 'Deadline(start));'; New = 'Deadline(_clock.GetTimestamp()) + (long)(_options.SafetyMargin.TotalSeconds * 2 * _clock.TimestampFrequency));' }
)

function Copy-Source {
    foreach ($item in 'Directory.Build.props', '.editorconfig') { Copy-Item (Join-Path $root $item) $work -Force }
    foreach ($folder in 'src', 'tests') {
        robocopy (Join-Path $root $folder) (Join-Path $work $folder) /E /XD bin obj data /NFL /NDL /NJH /NJS /NP | Out-Null
    }
}

$missed = 0
New-Item -ItemType Directory -Force $work | Out-Null
try {
    Copy-Source
    foreach ($mutant in $mutants) {
        $path = Join-Path $work $mutant.File
        $source = [IO.File]::ReadAllText($path)
        if (([regex]::Matches($source, [regex]::Escape($mutant.Old))).Count -ne 1) {
            throw "Mutant '$($mutant.Name)' no longer matches exactly one place in $($mutant.File)."
        }

        [IO.File]::WriteAllText($path, $source.Replace($mutant.Old, $mutant.New))
        $build = dotnet build (Join-Path $work 'tests\FlakeId.Tests') -c Release -m:1 --nologo -v q -p:TreatWarningsAsErrors=false
        if ($LASTEXITCODE -ne 0) { $build | Select-Object -Last 5; throw "Mutant '$($mutant.Name)' does not compile." }

        $run = dotnet test (Join-Path $work 'tests\FlakeId.Tests') -c Release --no-build --nologo `
            --filter 'FullyQualifiedName!~Postgres&FullyQualifiedName!~ProcessTests&FullyQualifiedName!~ServiceTests&FullyQualifiedName!~background_loop'
        $failed = @($run | Where-Object { $_ -match '^\s+Failed ' } | ForEach-Object { ($_ -replace '^\s+Failed FlakeId\.Tests\.', '') -replace ' \[.*$', '' })
        "{0}: {1} failed" -f $mutant.Name, $failed.Count
        $failed | ForEach-Object { "    $_" }
        if ($failed.Count -eq 0) { '    NOT CAUGHT'; $missed++ }
        [IO.File]::WriteAllText($path, $source)
    }
}
finally {
    Remove-Item -Recurse -Force $work
}

"{0} of {1} mutants caught" -f ($mutants.Count - $missed), $mutants.Count
exit $missed
