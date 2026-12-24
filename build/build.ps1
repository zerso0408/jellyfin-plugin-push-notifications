<#
.SYNOPSIS
    Builds the plugin into dist/: a folder to copy to the server's plugins directory, and a ZIP.
    The version comes from the plugin's meta.json.
#>
$ErrorActionPreference = "Stop"
python (Join-Path $PSScriptRoot "release.py") --build-only
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }
