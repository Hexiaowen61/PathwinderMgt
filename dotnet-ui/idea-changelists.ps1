# Rebalance IDEA changelists in <repo>\.idea\workspace.xml.
#
#   <UiListName>   -> changes whose path is under <UiFolder>\
#   <CoreListName> -> everything else (default list)
#
# Paths are resolved from this script's own location, so it works from any cwd.
# Workspace.xml is read/written as UTF-8 (BOM preserved) and validated before writing.

[CmdletBinding()]
param(
    [string]$UiFolder = 'dotnet-ui',
    [string]$UiListName = 'ui',
    [string]$CoreListName = 'core'
)

$ErrorActionPreference = 'Stop'

# --- locate the repository root and .idea\workspace.xml ---------------------
$root = Split-Path -Parent $PSScriptRoot
$xmlPath = Join-Path $root (Join-Path '.idea' 'workspace.xml')
if (-not (Test-Path $xmlPath)) {
    $xmlPath = Join-Path (Get-Location).Path (Join-Path '.idea' 'workspace.xml')
}
if (-not (Test-Path $xmlPath)) {
    Write-Host "workspace.xml not found (looked near $root and the current directory)." -ForegroundColor Red
    exit 1
}
Write-Host "workspace.xml: $xmlPath"

# --- read (encoding safe) ----------------------------------------------------
$bytes = [System.IO.File]::ReadAllBytes($xmlPath)
$hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
$raw = [System.IO.File]::ReadAllText($xmlPath, [System.Text.Encoding]::UTF8)

$startTag = '<component name="ChangeListManager">'
$i = $raw.IndexOf($startTag)
if ($i -lt 0) { Write-Host 'ChangeListManager component not found.' -ForegroundColor Red; exit 1 }
$endTag = '</component>'
$j = $raw.IndexOf($endTag, $i)
$block = $raw.Substring($i, $j - $i + $endTag.Length)

$backup = Join-Path $env:TEMP ('workspace.xml.bak-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
Copy-Item $xmlPath $backup -Force

$nl = "`r`n"
if (-not $raw.Contains($nl)) { $nl = "`n" }

$optionLines = @()
foreach ($line in ($block -split "`r?`n")) {
    if ($line -match '<option ') { $optionLines += $line.Trim() }
}

# --- reuse existing list ids so IDEA keeps recognising them ------------------
$defaultId = $null
$uiId = $null
foreach ($m in [regex]::Matches($block, '<list\b[^>]*>')) {
    $tag = $m.Value
    $id = ([regex]::Match($tag, 'id="([^"]+)"')).Groups[1].Value
    $name = ([regex]::Match($tag, 'name="([^"]+)"')).Groups[1].Value
    if ($id -and ($tag -match 'default="true"')) { $defaultId = $id }
    if ($id -and ($name -ieq $UiListName -or $name -ieq $UiFolder)) { $uiId = $id }
}
if (-not $defaultId) { $defaultId = [guid]::NewGuid().ToString() }
if (-not $uiId) { $uiId = [guid]::NewGuid().ToString() }

# --- split changes by path ---------------------------------------------------
$uiMarker = '/' + $UiFolder.Trim('/') + '/'
$uiChanges = New-Object System.Collections.Generic.List[string]
$coreChanges = New-Object System.Collections.Generic.List[string]
foreach ($m in [regex]::Matches($block, '<change\b[^>]*/>')) {
    $line = $m.Value.Trim()
    $after = ([regex]::Match($line, 'afterPath="([^"]*)"')).Groups[1].Value
    $before = ([regex]::Match($line, 'beforePath="([^"]*)"')).Groups[1].Value
    $subject = $after
    if (-not $subject) { $subject = $before }
    if ($subject -match [regex]::Escape($uiMarker)) { $uiChanges.Add($line) } else { $coreChanges.Add($line) }
}

# --- rebuild the component ---------------------------------------------------
$sb = New-Object System.Text.StringBuilder
[void]$sb.Append($startTag).Append($nl)
[void]$sb.Append('    <list default="true" id="').Append($defaultId).Append('" name="').Append($CoreListName).Append('" comment="">').Append($nl)
foreach ($c in ($coreChanges | Sort-Object)) { [void]$sb.Append('      ').Append($c).Append($nl) }
[void]$sb.Append('    </list>').Append($nl)
[void]$sb.Append('    <list id="').Append($uiId).Append('" name="').Append($UiListName).Append('" comment="">').Append($nl)
foreach ($c in ($uiChanges | Sort-Object)) { [void]$sb.Append('      ').Append($c).Append($nl) }
[void]$sb.Append('    </list>').Append($nl)
foreach ($o in $optionLines) { [void]$sb.Append('    ').Append($o).Append($nl) }
[void]$sb.Append('  </component>')

$newRaw = $raw.Substring(0, $i) + $sb.ToString() + $raw.Substring($i + $block.Length)

# --- validate before writing -------------------------------------------------
$probe = New-Object System.Xml.XmlDocument
try { $probe.LoadXml($newRaw) } catch {
    Write-Host ('XML validation failed, nothing written: ' + $_.Exception.Message) -ForegroundColor Red
    exit 1
}

[System.IO.File]::WriteAllText($xmlPath, $newRaw, (New-Object System.Text.UTF8Encoding($hasBom)))
Write-Host ("ok: {0} -> {1} change(s), {2} -> {3} change(s)" -f $UiListName, $uiChanges.Count, $CoreListName, $coreChanges.Count) -ForegroundColor Green
Write-Host ("backup: {0}" -f $backup)

$idea = Get-Process idea64, idea, studio64 -ErrorAction SilentlyContinue
if ($idea) {
    Write-Host 'note: IDEA is running; if the panel does not refresh, restart it (it rewrites this file on exit).' -ForegroundColor Yellow
}
