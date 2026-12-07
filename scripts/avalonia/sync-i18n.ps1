<#
.SYNOPSIS
    Validates key parity and deterministically formats UTF-8 JSON localization dictionaries in LivePhotoBox.Avalonia/Assets/Strings.
    Optionally imports from an explicit .resw directory when -ImportReswDir is supplied.
#>
[CmdletBinding()]
param(
    [string]$ImportReswDir = '',
    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'

function ConvertTo-JsonStringLiteral {
    param([string]$Value)
    if ($null -eq $Value) { return '""' }
    $sb = [System.Text.StringBuilder]::new($Value.Length + 8)
    [void]$sb.Append('"')
    foreach ($ch in $Value.ToCharArray()) {
        switch ($ch) {
            '"'  { [void]$sb.Append('\"') }
            '\'  { [void]$sb.Append('\\') }
            "`b" { [void]$sb.Append('\b') }
            "`f" { [void]$sb.Append('\f') }
            "`n" { [void]$sb.Append('\n') }
            "`r" { [void]$sb.Append('\r') }
            "`t" { [void]$sb.Append('\t') }
            default {
                $code = [int][char]$ch
                if ($code -lt 0x20) {
                    [void]$sb.AppendFormat('\u{0:x4}', $code)
                } else {
                    [void]$sb.Append($ch)
                }
            }
        }
    }
    [void]$sb.Append('"')
    return $sb.ToString()
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$targetDir = Join-Path $repoRoot 'LivePhotoBox.Avalonia\Assets\Strings'
if (-not (Test-Path -LiteralPath $targetDir)) {
    New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
}

$locales = @('zh-Hans', 'en-US')
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$loaded = @{}

foreach ($locale in $locales) {
    $dict = [System.Collections.Generic.SortedDictionary[string, string]]::new([System.StringComparer]::Ordinal)
    $jsonPath = Join-Path $targetDir "$locale.json"

    if (-not [string]::IsNullOrWhiteSpace($ImportReswDir)) {
        $reswPath = Join-Path $ImportReswDir "$locale\Resources.resw"
        if (-not (Test-Path -LiteralPath $reswPath -PathType Leaf)) {
            throw "Missing source resw file: $reswPath"
        }
        [xml]$doc = Get-Content -LiteralPath $reswPath -Raw -Encoding UTF8
        foreach ($node in $doc.root.data) {
            $name = [string]$node.name
            if ([string]::IsNullOrWhiteSpace($name)) { continue }
            $value = if ($null -ne $node.value) {
                if ($node.value -is [System.Xml.XmlElement]) { $node.value.InnerText } else { [string]$node.value }
            } else { '' }
            $dict[$name] = $value
        }
    } else {
        if (-not (Test-Path -LiteralPath $jsonPath -PathType Leaf)) {
            throw "Missing localization dictionary: $jsonPath"
        }
        $raw = Get-Content -LiteralPath $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($prop in $raw.PSObject.Properties) {
            $dict[[string]$prop.Name] = [string]$prop.Value
        }
    }

    $loaded[$locale] = $dict
}

$zhKeys = [System.Collections.Generic.HashSet[string]]::new($loaded['zh-Hans'].Keys, [System.StringComparer]::Ordinal)
$enKeys = [System.Collections.Generic.HashSet[string]]::new($loaded['en-US'].Keys, [System.StringComparer]::Ordinal)
$missingInEn = @($zhKeys | Where-Object { -not $enKeys.Contains($_) })
$missingInZh = @($enKeys | Where-Object { -not $zhKeys.Contains($_) })

if ($missingInEn.Count -gt 0 -or $missingInZh.Count -gt 0) {
    throw "Localization key mismatch! Missing in en-US: [$($missingInEn -join ', ')]; Missing in zh-Hans: [$($missingInZh -join ', ')]"
}

foreach ($locale in $locales) {
    $dict = $loaded[$locale]
    $lines = [System.Collections.Generic.List[string]]::new($dict.Count + 2)
    $lines.Add('{')
    $i = 0
    $total = $dict.Count
    foreach ($kv in $dict.GetEnumerator()) {
        $i++
        $comma = if ($i -lt $total) { ',' } else { '' }
        $k = ConvertTo-JsonStringLiteral $kv.Key
        $v = ConvertTo-JsonStringLiteral $kv.Value
        $lines.Add("  ${k}: ${v}${comma}")
    }
    $lines.Add('}')

    $outPath = Join-Path $targetDir "$locale.json"
    if (-not $CheckOnly) {
        [System.IO.File]::WriteAllText($outPath, ($lines -join "`n") + "`n", $utf8NoBom)
    }
    Write-Host ("Verified {0,-8} => {1} ({2} keys)" -f $locale, $outPath, $dict.Count)
}
