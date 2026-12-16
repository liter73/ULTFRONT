[CmdletBinding()]
param(
    [ValidateSet('Check', 'Run', 'Editor', 'VisualCheck')]
    [string]$Task = 'Check'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent

# Allow an explicit path without storing a machine-specific path in the repo.
$godot = $env:GODOT_BIN
if ($godot) {
    if (-not (Test-Path -LiteralPath $godot -PathType Leaf)) {
        throw 'GODOT_BIN must point to the Godot .NET executable.'
    }
} else {
    foreach ($name in @('Godot_v4.7.2-stable_mono_win64_console.exe', 'godot_console.exe', 'godot.exe')) {
        $command = Get-Command $name -CommandType Application -ErrorAction SilentlyContinue
        if ($command) {
            $godot = $command.Source
            break
        }
    }
}
if (-not $godot) {
    # WinGet can install the engine before this shell receives the updated PATH.
    $relativePath = 'Microsoft\WinGet\Packages\GodotEngine.GodotEngine.Mono_Microsoft.Winget.Source_8wekyb3d8bbwe\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64_console.exe'
    $candidate = Join-Path $env:LOCALAPPDATA $relativePath
    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
        $godot = $candidate
    }
}
if (-not $godot) {
    throw 'Godot .NET 4.7.2 was not found. Add it to PATH or set GODOT_BIN.'
}

function Invoke-GodotCheck {
    param([string[]]$Arguments)

    # Windows PowerShell treats native stderr as ErrorRecord; capture it before judging the exit code.
    $savedPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $output = (& $godot @Arguments 2>&1 | Out-String)
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $savedPreference
    }
    Write-Host $output.TrimEnd()
    if ($exitCode -ne 0 -or $output -match '(?m)^\s*(SCRIPT ERROR|ERROR):') {
        throw "Godot check failed (exit code $exitCode)."
    }
    return $output
}

Push-Location $projectRoot
try {
    $version = (& $godot --headless --version | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $version -notmatch '^4\.7\.2\.stable\.mono\.') {
        throw "Expected Godot .NET 4.7.2; found: $version"
    }

    & dotnet build Ultfront.sln --nologo
    if ($LASTEXITCODE -ne 0) {
        throw 'C# build failed.'
    }

    $null = Invoke-GodotCheck -Arguments @('--headless', '--path', $projectRoot, '--import')

    switch ($Task) {
        'Check' {
            & dotnet test --project tests/Simulation.Tests/Simulation.Tests.csproj --configuration Release
            if ($LASTEXITCODE -ne 0) { throw 'Simulation tests failed.' }
            # All test artifacts are isolated from user settings and ignored by Git.
            $null = New-Item -ItemType Directory -Path (Join-Path $projectRoot '.local') -Force
            $output = Invoke-GodotCheck -Arguments @('--headless', '--path', $projectRoot, '--', '--prototype-test')
            if ($output -notmatch '(?m)^PROTOTYPE CHECKS PASSED:') {
                throw 'Prototype integration checks did not complete.'
            }
            Write-Host 'CHECK PASSED: simulation, camera, input, settings and scene startup.'
        }
        'VisualCheck' {
            $null = New-Item -ItemType Directory -Path (Join-Path $projectRoot '.local') -Force
            $output = Invoke-GodotCheck -Arguments @('--path', $projectRoot, '--audio-driver', 'Dummy', '--', '--prototype-test')
            if ($output -notmatch '(?m)^PROTOTYPE CHECKS PASSED:') { throw 'Visual checks did not complete.' }
            Write-Host 'VISUAL CHECK PASSED: screenshots are in .local/.'
        }
        'Run' {
            & $godot --path $projectRoot
            if ($LASTEXITCODE -ne 0) { throw 'Application exited with an error.' }
        }
        'Editor' {
            & $godot --editor --path $projectRoot
            if ($LASTEXITCODE -ne 0) { throw 'Editor exited with an error.' }
        }
    }
} finally {
    Pop-Location
}
