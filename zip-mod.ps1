<#
Builds the deployable mod zip from bin\, forcing forward-slash entry names.

Why this script exists: PowerShell's Compress-Archive (and even raw
[System.IO.Compression.ZipFile]::CreateFromDirectory, on this legacy
System.IO.Compression.FileSystem stack under PowerShell 5.1) writes zip entry
names using the Windows backslash separator ("assets\enrichedpanning\..."),
which is non-conformant with the zip spec (forward slash required). Windows
tools tolerate it, but a Linux-hosted dedicated server reads a backslash as a
literal character in the filename, not a folder separator - so everything
under assets\ silently fails to register as being inside an "assets" folder,
while root-level files (modinfo.json, the .dll) are unaffected. Building
entries manually with ZipArchive.CreateEntry() and an explicitly forward-slash
relative path sidesteps that bug entirely, regardless of PowerShell/.NET
version quirks.
#>
param(
	[string]$BinDir = (Join-Path $PSScriptRoot 'bin'),
	[string]$ModInfoPath = (Join-Path $PSScriptRoot 'modinfo.json'),
	# Local game client's own Mods folder (Atlas launcher profile) - kept in sync on every build so a
	# fresh version is always ready to test without a manual copy/delete step.
	[string]$ClientModsDir = "$env:APPDATA\com.atlas.app\games\vintage-story\d94b822c-7671-4824-8587-273eba43e643\data\Mods"
)

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$modinfo = Get-Content $ModInfoPath -Raw | ConvertFrom-Json
$version = $modinfo.version
$zipPath = Join-Path $PSScriptRoot "enrichedpanning_$version.zip"

if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

$files = Get-ChildItem -Path $BinDir -Recurse -File
$zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
	foreach ($file in $files) {
		$relative = $file.FullName.Substring($BinDir.Length + 1) -replace '\\', '/'
		$entry = $zip.CreateEntry($relative, [System.IO.Compression.CompressionLevel]::Optimal)
		$entryStream = $entry.Open()
		try {
			$fileStream = [System.IO.File]::OpenRead($file.FullName)
			try { $fileStream.CopyTo($entryStream) }
			finally { $fileStream.Dispose() }
		}
		finally { $entryStream.Dispose() }
	}
}
finally { $zip.Dispose() }

Write-Output "Built $zipPath ($($files.Count) files)"

# Sanity check: fail loudly if any entry still has a backslash - would silently
# break asset discovery on a Linux dedicated server again.
$verify = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
	$bad = $verify.Entries | Where-Object { $_.FullName -like '*\*' }
	if ($bad) {
		Write-Error "Zip contains $($bad.Count) entries with backslash separators - fix not applied correctly."
		exit 1
	}
	Write-Output "Verified: all $($verify.Entries.Count) entries use forward-slash separators."
}
finally { $verify.Dispose() }

# Deploy to the local client's Mods folder - removes any older enrichedpanning_*.zip there first so
# stale versions never linger alongside the new one (the exact scenario that causes "Assembly with
# same name is already loaded", see EnrichedPanningModSystem.Start).
if (Test-Path $ClientModsDir) {
	Get-ChildItem -Path $ClientModsDir -Filter 'enrichedpanning_*.zip' | Remove-Item -Force
	Copy-Item -Path $zipPath -Destination $ClientModsDir -Force
	Write-Output "Deployed to $ClientModsDir"
}
else {
	Write-Warning "Client Mods folder not found at $ClientModsDir - skipped deployment."
}
