# Writes SCPBrowser/Help/ThirdPartyNotices.txt: every package the program ships, with its licence, its copyright and the
# notices the package itself carries. Run it after a package was added, removed or updated, on a Release build:
#
#   powershell -ExecutionPolicy Bypass -File third-party/make-notices.ps1
#
# The packages come from SCPBrowser.deps.json and what they say from their folders in the NuGet cache; components.json holds
# what a package does not say and the components that are not packages; texts/ holds the common licences. It stops when a
# package does not name its licence or a licence has no text.
param([string]$Deps = "$PSScriptRoot\..\SCPBrowser\bin\Release\net10.0-windows7.0\SCPBrowser.deps.json")
$ErrorActionPreference = 'Stop'
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
$utf8 = New-Object System.Text.UTF8Encoding $false
function Read-Text([string]$path) { ([IO.File]::ReadAllText($path) -replace "`r`n?", "`n").Trim() }
$known = Read-Text "$PSScriptRoot\components.json" | ConvertFrom-Json
function Get-Known([string]$name, [string]$field) {
    foreach ($entry in $known.packages.PSObject.Properties) {
        if ($name -like $entry.Name -and $entry.Value.$field) { return $entry.Value.$field }
    }
}

$components = @(); $ownTexts = @(); $notices = [ordered]@{}
$libraries = (Read-Text $Deps | ConvertFrom-Json).libraries.PSObject.Properties | Where-Object { $_.Value.type -eq 'package' }
foreach ($library in $libraries) {
    $name, $version = $library.Name -split '/'
    $folder = Join-Path $cache "$name\$version".ToLowerInvariant()
    $spec = ([xml](Read-Text (Get-ChildItem $folder -Filter *.nuspec)[0].FullName)).package.metadata
    $files = @(Get-ChildItem $folder -File) + @(Get-ChildItem (Join-Path $folder 'Notices') -File -ErrorAction SilentlyContinue)
    $own = $files | Where-Object { $_.Name -match '^licen[sc]e|^copying' } | Select-Object -First 1
    $ownText = if ($own) { Read-Text $own.FullName }

    $licence = Get-Known $name 'licence'
    if (-not $licence -and $spec.license.type -eq 'expression') { $licence = $spec.license.InnerText }
    if (-not $licence) { throw "$name $version does not name its licence. Look it up and add it to components.json." }
    $copyright = Get-Known $name 'copyright'
    if (-not $copyright -and $ownText) {
        $copyright = (($ownText -split "`n") | Where-Object { $_ -match '^\s*copyright\b.*(\d{4}|\u00a9|\(c\))' } | ForEach-Object { $_.Trim() }) -join ', '
    }
    if (-not $copyright) { $copyright = $spec.copyright }
    $components += [pscustomobject]@{ Name = $name; Version = $version; Licence = $licence; Copyright = $copyright
        Source = $(if ($spec.projectUrl) { $spec.projectUrl } else { $spec.repository.url }); Note = Get-Known $name 'note' }

    if (-not (Test-Path "$PSScriptRoot\texts\$($licence -replace '-or-later$', '').txt")) {
        if (-not $ownText) { throw "The text of the licence '$licence' ($name) is neither in texts/ nor in the package." }
        $ownTexts += [pscustomobject]@{ Name = "$licence ($name)"; Text = $ownText }
    }
    foreach ($file in ($files | Where-Object { $_.Name -match 'notices?\.txt$' })) {
        $text = Read-Text $file.FullName
        if (-not $notices.Contains($text)) { $notices[$text] = @() }
        $notices[$text] += "$name $version"
    }
}
foreach ($other in $known.others) {
    $components += [pscustomobject]@{ Name = $other.name; Version = $other.version; Licence = $other.licence
        Copyright = $other.copyright; Source = $other.source; Note = $other.note }
}

$line = '=' * 78
$out = New-Object System.Collections.Generic.List[string]
$out.Add("THIRD-PARTY NOTICES`n`nSCPBrowser ships with the components below. Each stays under its own licence and copyright; the`nlicence texts and the notices the components carry follow the list.`n")
$out.Add("$line`nCOMPONENTS`n$line")
foreach ($c in ($components | Sort-Object Name)) {
    $entry = "`n$($c.Name) $($c.Version)`n    Licence: $($c.Licence)"
    if ($c.Copyright) { $entry += "`n    $($c.Copyright)" }
    if ($c.Source) { $entry += "`n    $($c.Source)" }
    if ($c.Note) { $entry += "`n    $($c.Note)" }
    $out.Add($entry)
}
$used = @($components | ForEach-Object { $_.Licence -replace '-or-later$', '' })
if (($components | Where-Object { $_.Note -match 'Apache-2.0' })) { $used += 'Apache-2.0' }
foreach ($text in (Get-ChildItem "$PSScriptRoot\texts" -Filter *.txt | Sort-Object Name)) {
    if ($used -contains $text.BaseName) { $out.Add("`n$line`nLICENCE: $($text.BaseName)`n$line`n`n$(Read-Text $text.FullName)") }
}
foreach ($text in $ownTexts) { $out.Add("`n$line`nLICENCE: $($text.Name)`n$line`n`n$($text.Text)") }
foreach ($text in $notices.Keys) { $out.Add("`n$line`nNOTICES CARRIED BY: $($notices[$text] -join ', ')`n$line`n`n$text") }
$target = "$PSScriptRoot\..\SCPBrowser\Help\ThirdPartyNotices.txt"
$all = ($out -join "`n") -replace "`n", "`r`n"
[IO.File]::WriteAllText($target, "$all`r`n", $utf8)
"$($components.Count) components, $((Get-Item $target).Length) bytes"
