[CmdletBinding()]
param(
    [string]$OutputDirectory = (Split-Path -Parent $PSScriptRoot),
    [string]$VerifyOnly
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Test-ArtifactPaths([byte[]]$Bytes, [string[]]$Tokens) {
    $pattern = '(?i)[a-z]:[\\/](?![\\/])[a-z0-9._ -]{2,}|\\\\[a-z0-9._-]+\\[a-z0-9._-]+\\|(?:^|[/\\])(?:users|home|volumes|tmp|private[/\\](?:tmp|var)|mnt[/\\][a-z])[/\\][a-z0-9._-]+'
    $encodings = @([Text.Encoding]::GetEncoding(28591), [Text.Encoding]::Unicode, [Text.Encoding]::BigEndianUnicode, [Text.Encoding]::UTF8)
    foreach ($encoding in $encodings) {
        $offsets = if ($encoding.CodePage -in @(1200,1201)) { @(0,1) } else { @(0) }
        foreach ($offset in $offsets) {
            if ($Bytes.Length -le $offset) { continue }
            $text = $encoding.GetString($Bytes, $offset, $Bytes.Length - $offset)
            if ($text -match $pattern) { return $false }
            if ($text.IndexOf('.pdb',[StringComparison]::OrdinalIgnoreCase) -ge 0) { return $false }
            foreach ($token in $Tokens) {
                if ($token -and $text.IndexOf($token,[StringComparison]::OrdinalIgnoreCase) -ge 0) { return $false }
            }
        }
    }
    return $true
}

function Assert-DebugDirectory([byte[]]$Bytes, [int]$Pe) {
    $opt = $Pe + 24
    $optSize = [BitConverter]::ToUInt16($Bytes,$Pe+20)
    $sections = [BitConverter]::ToUInt16($Bytes,$Pe+6)
    if ($optSize -lt 112 -or $opt+$optSize+40*$sections -gt $Bytes.Length) { throw 'Malformed PE headers.' }
    $dirCount = [BitConverter]::ToUInt32($Bytes,$opt+108)
    if ($dirCount -le 6) { return }
    if ($optSize -lt 168) { throw 'Malformed PE debug directory.' }
    [long]$rva = [BitConverter]::ToUInt32($Bytes,$opt+160)
    [long]$size = [BitConverter]::ToUInt32($Bytes,$opt+164)
    if ($rva -eq 0 -and $size -eq 0) { return }
    if ($rva -eq 0 -or $size -eq 0 -or $size % 28 -ne 0) { throw 'Malformed PE debug directory.' }
    for ($i=0; $i -lt $sections; $i++) {
        $section = $opt+$optSize+40*$i
        [long]$va = [BitConverter]::ToUInt32($Bytes,$section+12)
        [long]$rawSize = [BitConverter]::ToUInt32($Bytes,$section+16)
        [long]$raw = [BitConverter]::ToUInt32($Bytes,$section+20)
        if ($rva -lt $va -or $rva+$size -gt $va+$rawSize) { continue }
        $start = $raw+$rva-$va
        if ($start+$size -gt $Bytes.Length) { throw 'Malformed PE debug directory.' }
        for ($entry=$start; $entry -lt $start+$size; $entry+=28) {
            $type = [BitConverter]::ToUInt32($Bytes,[int]$entry+12)
            if ($type -notin @(12,13,16)) { throw 'Unexpected PE debug record; PDB records are not allowed.' }
        }
        return
    }
    throw 'Unmapped PE debug directory.'
}

function Assert-Artifact([string]$Path, [string[]]$Tokens) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    if (-not (Test-ArtifactPaths $bytes $Tokens)) { throw 'Native artifact contains a local build or PDB identifier.' }
    if ($bytes.Length -lt 256 -or $bytes[0] -ne 77 -or $bytes[1] -ne 90) { throw 'Expected an x64 PE DLL.' }
    $pe = [BitConverter]::ToInt32($bytes,60)
    if ($pe -lt 64 -or $pe -gt $bytes.Length-26 -or [BitConverter]::ToUInt32($bytes,$pe) -ne 0x4550 -or
        [BitConverter]::ToUInt16($bytes,$pe+4) -ne 0x8664 -or [BitConverter]::ToUInt16($bytes,$pe+24) -ne 0x20B -or
        -not ([BitConverter]::ToUInt16($bytes,$pe+22) -band 0x2000)) { throw 'Expected an x64 PE DLL.' }
    Assert-DebugDirectory $bytes $pe
    if ([IO.File]::Exists([IO.Path]::ChangeExtension($Path,'pdb'))) { throw 'Unexpected native PDB beside the DLL.' }
}

$source = $PSScriptRoot
$roots = [ordered]@{}
function Add-Root([string]$Path, [string]$Alias) {
    if ($Path) { $roots[[IO.Path]::GetFullPath($Path).TrimEnd('\','/')] = $Alias }
}
Add-Root $HOME '/build/home-root'
Add-Root ([Environment]::GetEnvironmentVariable('USERPROFILE')) '/build/home-root'
Add-Root ([IO.Path]::GetTempPath()) '/build/temp-root'
Add-Root $env:TEMP '/build/temp-root'
Add-Root $env:TMP '/build/temp-root'
Add-Root (Join-Path $HOME '.cargo') '/cargo'
Add-Root (Join-Path $HOME '.rustup') '/rustup'
Add-Root $env:CARGO_HOME '/cargo'
Add-Root $env:RUSTUP_HOME '/rustup'
Add-Root $env:CARGO_TARGET_DIR '/build/target'
Add-Root $source '/noire/source'
function Get-Tokens() {
    @([Environment]::UserName) + @(foreach ($path in $roots.Keys) { $path; $path.Replace('\','/') })
}

$sentinel = 'BuildPathSentinel'
foreach ($encoding in @([Text.Encoding]::ASCII,[Text.Encoding]::Unicode,[Text.Encoding]::BigEndianUnicode)) {
    foreach ($sample in @((Join-Path $HOME $sentinel), ('/Users/'+$sentinel+'/source'), ('/home/'+$sentinel+'/target'), ($sentinel+'.pdb'), $sentinel)) {
        $tokens = if ($sample -eq $sentinel) { @($sentinel) } else { @() }
        [byte[]]$encoded = @(127) + $encoding.GetBytes($sample)
        if (Test-ArtifactPaths $encoded $tokens) { throw 'Native artifact path check failed its negative control.' }
    }
}
if ($VerifyOnly) {
    Assert-Artifact ([IO.Path]::GetFullPath($VerifyOnly)) (Get-Tokens)
    return
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('noire-adblock-' + [Guid]::NewGuid().ToString('N'))
$sourceCopy = Join-Path $work 'source'
$target = Join-Path $work 'target'
$sysroot = & rustc --print sysroot 2>$null
if ($LASTEXITCODE -ne 0 -or -not $sysroot) { throw 'An installed x64 MSVC Rust toolchain is required.' }
Add-Root $sysroot '/rust-toolchain'
Add-Root $work '/noire/build'
Add-Root $sourceCopy '/noire/source'
Add-Root $target '/noire/target'
$prevFlags = $env:CARGO_ENCODED_RUSTFLAGS
$prevIncremental = $env:CARGO_INCREMENTAL
$prevLink = [Environment]::GetEnvironmentVariable('_LINK_')
try {
    [IO.Directory]::CreateDirectory($sourceCopy) | Out-Null
    foreach ($part in @('Cargo.toml','Cargo.lock','src')) {
        Copy-Item -LiteralPath (Join-Path $source $part) -Destination $sourceCopy -Recurse
    }
    if (Test-Path -LiteralPath (Join-Path $source 'build.rs')) { throw 'Review the crate inputs before rebuilding its native artifact.' }
    $flags = [Collections.Generic.List[string]]::new()
    foreach ($from in ($roots.Keys | Sort-Object Length)) {
        foreach ($form in @($from, $from.Replace('\','/'), ('\\?\' + $from))) {
            $flags.Add(('--remap-path-prefix={0}={1}' -f $form, $roots[$from]))
        }
    }
    foreach ($flag in @('-Cdebuginfo=0','-Cstrip=symbols','-Clink-arg=/DEBUG:NONE','-Clink-arg=/Brepro')) {
        $flags.Add($flag)
    }
    $env:CARGO_ENCODED_RUSTFLAGS = $flags -join [char]31
    $env:CARGO_INCREMENTAL = '0'
    # Explicit target flags do not apply to host build scripts or proc macros.
    [Environment]::SetEnvironmentVariable('_LINK_','/DEBUG:NONE /Brepro')
    Push-Location -LiteralPath $sourceCopy
    try {
        & cargo build --frozen --locked --offline --quiet --release --target x86_64-pc-windows-msvc --target-dir $target 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Locked offline Cargo build failed. Check the installed toolchain and local package cache.' }
    }
    finally { Pop-Location }

    if (Get-ChildItem -LiteralPath $target -File -Recurse -Force -Filter '*.pdb' | Select-Object -First 1) {
        throw 'Cargo target contains a PDB.'
    }
    $candidate = Join-Path $target 'x86_64-pc-windows-msvc/release/noire_adblock.dll'
    Assert-Artifact $candidate (Get-Tokens)
    $out = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
    $leaf = 'noire_adblock.dll'
    $digest = (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash
    $dll = Join-Path $out $leaf
    if ([IO.File]::Exists([IO.Path]::ChangeExtension($dll,'pdb'))) { throw 'Unexpected native PDB at destination.' }
    $sum = Join-Path $out ($leaf + '.sha256')
    $suffix = '.' + [Guid]::NewGuid().ToString('N') + '.new'
    try {
        [IO.File]::Copy($candidate, $dll+$suffix)
        [IO.File]::WriteAllText($sum+$suffix, $digest + [Environment]::NewLine, [Text.Encoding]::ASCII)
        foreach ($path in @($dll,$sum)) {
            if ([IO.File]::Exists($path)) { [IO.File]::Replace($path+$suffix,$path,[System.Management.Automation.Language.NullString]::Value) }
            else { [IO.File]::Move($path+$suffix,$path) }
        }
    }
    finally {
        foreach ($path in @("$dll$suffix","$sum$suffix")) { if ([IO.File]::Exists($path)) { [IO.File]::Delete($path) } }
    }
    Write-Output ("Verified " + $leaf + " SHA256 " + $digest)
}
finally {
    [Environment]::SetEnvironmentVariable('CARGO_ENCODED_RUSTFLAGS',$prevFlags)
    [Environment]::SetEnvironmentVariable('CARGO_INCREMENTAL',$prevIncremental)
    [Environment]::SetEnvironmentVariable('_LINK_',$prevLink)
    $expectedRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/')
    $absolute = [IO.Path]::GetFullPath($work)
    if (([IO.Path]::GetDirectoryName($absolute) -eq $expectedRoot) -and ([IO.Path]::GetFileName($absolute) -match '^noire-adblock-[0-9a-f]{32}$') -and [IO.Directory]::Exists($absolute)) {
        Remove-Item -LiteralPath $absolute -Recurse -Force
    }
}
