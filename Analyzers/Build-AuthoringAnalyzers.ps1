#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $UnityEditor,
    [Parameter(Mandatory)] [string[]] $Sources,
    [Parameter(Mandatory)] [string] $Output
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$editor = (Resolve-Path -LiteralPath $UnityEditor).ProviderPath
$data = Join-Path (Split-Path -Parent $editor) 'Data'
$dotnet = Join-Path $data 'DotNetSdk/dotnet.exe'
$compiler = Join-Path $data 'DotNetSdk/sdk/8.0.318/Roslyn/bincore/csc.dll'
$common = Join-Path $data 'Tools/BuildPipeline/Unity.Analyzers.Common'
$references = @(
    (Join-Path $data 'DotNetSdk/sdk/8.0.318/ref/netstandard.dll')
    (Join-Path $common 'Microsoft.CodeAnalysis.dll')
    (Join-Path $common 'Microsoft.CodeAnalysis.CSharp.dll')
    (Join-Path $common 'System.Collections.Immutable.dll')
    (Join-Path $common 'System.Memory.dll')
)
$sourcePaths = @($Sources | ForEach-Object { (Resolve-Path -LiteralPath $_).ProviderPath })
$outputPath = [IO.Path]::GetFullPath($Output)
foreach ($required in @($dotnet, $compiler) + $references) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "Missing Unity 6000.5.7f1 analyzer compiler input '$required'."
    }
}
if ([IO.Path]::GetExtension($outputPath) -ne '.dll') {
    throw 'Use a .dll output path for the analyzer.'
}

$scratch = Join-Path ([IO.Path]::GetTempPath()) ("dingo-analyzers-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
$candidate = Join-Path $scratch ([IO.Path]::GetFileName($outputPath))
$options = @('-nologo', '-noconfig', '-nostdlib+', '-target:library', '-deterministic+', '-optimize+', '-langversion:10.0', "-out:$candidate")
$options += @($references | ForEach-Object { "-r:$_" })
try {
    & $dotnet $compiler @options @sourcePaths
    if ($LASTEXITCODE -ne 0) {
        throw "Analyzer compilation failed with compiler exit $LASTEXITCODE."
    }

    New-Item -ItemType Directory -Path (Split-Path -Parent $outputPath) -Force | Out-Null
    if (-not (Test-Path -LiteralPath $outputPath) -or (Get-FileHash -LiteralPath $candidate).Hash -ne (Get-FileHash -LiteralPath $outputPath).Hash) {
        Copy-Item -LiteralPath $candidate -Destination $outputPath -Force
    }
    Get-FileHash -LiteralPath $outputPath
}
finally {
    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
        Remove-Item -LiteralPath $candidate
    }
    Remove-Item -LiteralPath $scratch
}