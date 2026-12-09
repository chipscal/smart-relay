<#
.SYNOPSIS
    Publishes the issue drafts of local/issues/ on GitHub (owner only).

.DESCRIPTION
    Checks every draft against the format of docs/issues.md, creates the missing labels and updates the changed ones,
    publishes the drafts that are not published yet (blockers first), replaces draft references
    with issue numbers and records the draft -> issue map in local/issues/published.json.
    Run it from any folder. Publication targets this checkout's GitHub origin and needs an authenticated GitHub CLI (gh).

.PARAMETER DryRun
    Checks the drafts and prints what would be created, without calling GitHub.

.PARAMETER DeletePublished
    After a successful run, deletes the draft files that are published (listed in published.json).
    published.json itself is kept: later drafts may still refer to published issues.

.EXAMPLE
    .\scripts\publish-issue-drafts.ps1 -DryRun
    .\scripts\publish-issue-drafts.ps1
    .\scripts\publish-issue-drafts.ps1 -DeletePublished
#>
[CmdletBinding()]
param(
    [switch]$DryRun,
    [switch]$DeletePublished,
    [string]$DraftsDir
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $DraftsDir)
{
    $DraftsDir = Join-Path $repoRoot 'local\issues'
}
$DraftsDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DraftsDir)
$mapPath = Join-Path $DraftsDir 'published.json'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

# Labels of docs/issues.md, section 2
$labelDefinitions = @(
    @{ Name = 'type/bug';          Color = 'd73a4a'; Description = 'Wrong behaviour' },
    @{ Name = 'type/security';     Color = 'b60205'; Description = 'Security or data-exposure problem' },
    @{ Name = 'type/enhancement';  Color = 'a2eeef'; Description = 'New behaviour or feature' },
    @{ Name = 'type/cleanup';      Color = 'c5def5'; Description = 'Removal of dead or legacy code, files or infrastructure' },
    @{ Name = 'type/maintenance';  Color = 'bfd4f2'; Description = 'Upgrades, tooling, repository and CI hygiene' },
    @{ Name = 'type/design';       Color = 'd4c5f9'; Description = 'Design review: a decision is needed before any code' },
    @{ Name = 'type/triage';       Color = 'fef2c0'; Description = 'Unverified findings to check and split into issues' },
    @{ Name = 'priority/high';     Color = 'b60205'; Description = 'Blocks normal use or risks data loss' },
    @{ Name = 'priority/normal';   Color = 'fbca04'; Description = 'Standard priority' },
    @{ Name = 'priority/low';      Color = '0e8a16'; Description = 'When there is time' },
    @{ Name = 'area/firmware';     Color = '1d76db'; Description = 'ESP32 firmware and board support' },
    @{ Name = 'area/app';          Color = '1d76db'; Description = '.NET MAUI device management app' },
    @{ Name = 'area/protocol';     Color = '1d76db'; Description = 'Discovery, MQTT, and shared device data formats' },
    @{ Name = 'area/infra';        Color = '1d76db'; Description = 'Containers, CI, repository, local environment' },
    @{ Name = 'area/testing';      Color = '1d76db'; Description = 'Tests and test procedures' },
    @{ Name = 'area/docs';         Color = '1d76db'; Description = 'Documentation' },
    @{ Name = 'agent-ready';       Color = '0e8a16'; Description = 'Complete, no open questions: an agent may take it' },
    @{ Name = 'needs-owner';       Color = 'e99695'; Description = 'Waiting for a decision of the owner' },
    @{ Name = 'pending-verification'; Color = 'fbca04'; Description = 'Checks on this pull request are deferred to the end of the sprint' }
)
$knownLabels = $labelDefinitions | ForEach-Object { $_.Name }

# Sections of .github/ISSUE_TEMPLATE/agent-task.yml, in order
$sectionOrder = @('Summary', 'Where', 'Details', 'Acceptance criteria', 'Suggested approach',
                  'Verification', 'Dependencies', 'Related', 'Open questions')
$requiredSections = @('Summary', 'Where', 'Details', 'Acceptance criteria', 'Verification', 'Dependencies')

$draftReferencePattern = '`([a-z0-9][a-z0-9-]*)\.md`'

function Read-PublishedMap
{
    $toRet = @{}
    if (Test-Path $mapPath)
    {
        $json = [System.IO.File]::ReadAllText($mapPath) | ConvertFrom-Json
        foreach ($property in $json.PSObject.Properties)
        {
            $toRet[$property.Name] = [int]$property.Value
        }
    }
    return $toRet
}

function Save-PublishedMap($map)
{
    $ordered = [ordered]@{}
    foreach ($key in ($map.Keys | Sort-Object))
    {
        $ordered[$key] = $map[$key]
    }
    [System.IO.File]::WriteAllText($mapPath, ($ordered | ConvertTo-Json), $utf8NoBom)
}

function Split-InlineList([string]$value)
{
    $trimmed = $value.Trim()
    if ($trimmed.StartsWith('[') -and $trimmed.EndsWith(']'))
    {
        $trimmed = $trimmed.Substring(1, $trimmed.Length - 2)
    }
    return @($trimmed.Split(',') | ForEach-Object { $_.Trim().Trim('"', "'") } | Where-Object { $_ -ne '' })
}

function Remove-OuterQuotes([string]$value)
{
    # Only one pair of matching outer quotes: quotes inside the title are kept
    $trimmed = $value.Trim()
    if ($trimmed.Length -ge 2 -and ($trimmed[0] -eq '"' -or $trimmed[0] -eq "'") -and $trimmed[-1] -eq $trimmed[0])
    {
        return $trimmed.Substring(1, $trimmed.Length - 2)
    }
    return $trimmed
}

function Read-Draft([string]$path)
{
    $text = [System.IO.File]::ReadAllText($path) -replace "`r`n", "`n"
    $draft = [ordered]@{
        Id        = [System.IO.Path]::GetFileNameWithoutExtension($path)
        Title     = $null
        Labels    = @()
        DependsOn = @()
        Body      = $null
        Errors    = New-Object System.Collections.Generic.List[string]
    }

    $match = [regex]::Match($text, '\A---\n(.*?)\n---\n(.*)\z', [System.Text.RegularExpressions.RegexOptions]::Singleline)
    if (-not $match.Success)
    {
        $draft.Errors.Add('missing front matter (--- ... ---) at the top of the file')
        return $draft
    }

    foreach ($line in $match.Groups[1].Value.Split("`n"))
    {
        $keyValue = [regex]::Match($line, '^\s*([a-z_]+)\s*:\s*(.*)$')
        if (-not $keyValue.Success)
        {
            continue
        }
        $value = $keyValue.Groups[2].Value
        switch ($keyValue.Groups[1].Value)
        {
            'title'      { $draft.Title = Remove-OuterQuotes $value }
            'labels'     { $draft.Labels = Split-InlineList $value }
            'depends_on' { $draft.DependsOn = Split-InlineList $value }
            default      { $draft.Errors.Add("unknown front matter key '$($keyValue.Groups[1].Value)'") }
        }
    }
    $draft.Body = $match.Groups[2].Value.Trim() + "`n"
    return $draft
}

function Get-Sections([string]$body)
{
    # Headings inside fenced code blocks are not sections
    $toRet = [ordered]@{}
    $current = $null
    $inFence = $false
    foreach ($line in $body.Split("`n"))
    {
        if ($line -match '^\s*(```|~~~)')
        {
            $inFence = -not $inFence
        }
        if (-not $inFence -and $line -match '^(#{1,3}) (.+)$')
        {
            $current = $Matches[2].Trim()
            if ($Matches[1] -ne '###')
            {
                $current = "<$($Matches[1])> $current"
            }
            $toRet[$current] = New-Object System.Text.StringBuilder
            continue
        }
        if ($current)
        {
            [void]$toRet[$current].AppendLine($line)
        }
    }
    return $toRet
}

function Test-Draft($draft, $draftIds, $publishedMap)
{
    $errors = $draft.Errors
    if (-not $draft.Body)
    {
        return
    }
    if (-not $draft.Title)
    {
        $errors.Add('empty title')
    }

    foreach ($label in $draft.Labels)
    {
        if ($knownLabels -notcontains $label)
        {
            $errors.Add("unknown label '$label'")
        }
    }
    $typeCount = @($draft.Labels | Where-Object { $_ -like 'type/*' }).Count
    $priorityCount = @($draft.Labels | Where-Object { $_ -like 'priority/*' }).Count
    $areaCount = @($draft.Labels | Where-Object { $_ -like 'area/*' }).Count
    if ($typeCount -ne 1)     { $errors.Add("needs exactly one type/ label (found $typeCount)") }
    if ($priorityCount -ne 1) { $errors.Add("needs exactly one priority/ label (found $priorityCount)") }
    if ($areaCount -lt 1)     { $errors.Add('needs at least one area/ label') }
    if (($draft.Labels -contains 'agent-ready') -and ($draft.Labels -contains 'needs-owner'))
    {
        $errors.Add('agent-ready and needs-owner together')
    }

    if (-not $draft.Body.StartsWith('### '))
    {
        $errors.Add('the body must start with the first section (### Summary)')
    }
    $sections = Get-Sections $draft.Body
    $names = @($sections.Keys)
    foreach ($name in $names)
    {
        if ($sectionOrder -notcontains $name)
        {
            $errors.Add("unexpected heading '$name' (only ### sections of the template are allowed)")
        }
    }
    foreach ($required in $requiredSections)
    {
        if ($names -notcontains $required)
        {
            $errors.Add("missing section '### $required'")
        }
        elseif ($sections[$required].ToString().Trim() -eq '')
        {
            $errors.Add("empty section '### $required'")
        }
    }
    $positions = @($names | Where-Object { $sectionOrder -contains $_ } | ForEach-Object { [array]::IndexOf($sectionOrder, $_) })
    for ($k = 1; $k -lt $positions.Count; $k++)
    {
        if ($positions[$k] -le $positions[$k - 1])
        {
            $errors.Add('sections are not in the template order')
            break
        }
    }

    if ($names -contains 'Acceptance criteria' -and $sections['Acceptance criteria'].ToString() -notmatch '- \[ \]')
    {
        $errors.Add("'Acceptance criteria' has no '- [ ]' checklist")
    }

    $dependencies = ''
    if ($names -contains 'Dependencies')
    {
        $dependencies = $sections['Dependencies'].ToString()
    }
    foreach ($dependency in $draft.DependsOn)
    {
        # An issue already on GitHub is referred to by its number, so no draft or map is needed
        if ($dependency -match '^\d+$')
        {
            if ($dependencies -notmatch "(?m)^- Blocked by #$dependency\s*$")
            {
                $errors.Add("depends_on '$dependency' is not listed in '### Dependencies' as '- Blocked by #$dependency'")
            }
            continue
        }
        if (($draftIds -notcontains $dependency) -and -not $publishedMap.ContainsKey($dependency))
        {
            $errors.Add("depends_on '$dependency' is neither a draft nor a published issue")
        }
        if ($dependencies -notmatch [regex]::Escape("``$dependency.md``"))
        {
            $errors.Add("depends_on '$dependency' is not listed in '### Dependencies'")
        }
    }
    if ($draft.DependsOn.Count -eq 0 -and $dependencies.Trim() -ne 'None')
    {
        $errors.Add("'### Dependencies' must be 'None' when depends_on is empty")
    }

}

function Resolve-References([string]$body, $publishedMap)
{
    return [regex]::Replace($body, $draftReferencePattern, {
        param($match)
        $id = $match.Groups[1].Value
        if ($publishedMap.ContainsKey($id))
        {
            return "#$($publishedMap[$id])"
        }
        return $match.Value
    })
}

function Get-PublishOrder($drafts)
{
    # Blockers first; a cycle is an error
    $byId = @{}
    foreach ($draft in $drafts) { $byId[$draft.Id] = $draft }
    $toRet = New-Object System.Collections.Generic.List[object]
    $state = @{}

    function Visit($id, $path)
    {
        if ($state[$id] -eq 'done') { return }
        if ($state[$id] -eq 'visiting')
        {
            throw "dependency cycle: $($path -join ' -> ') -> $id"
        }
        $state[$id] = 'visiting'
        foreach ($dependency in $byId[$id].DependsOn)
        {
            if ($byId.ContainsKey($dependency))
            {
                Visit $dependency ($path + $id)
            }
        }
        $state[$id] = 'done'
        $toRet.Add($byId[$id])
    }

    foreach ($draft in ($drafts | Sort-Object { $_.Id }))
    {
        Visit $draft.Id @()
    }
    return $toRet
}

function ConvertTo-NativeArgument([string]$value)
{
    # Windows PowerShell 5.1 drops embedded double quotes when calling native programs
    if ($PSVersionTable.PSVersion.Major -lt 7)
    {
        return $value.Replace('"', '\"')
    }
    return $value
}

function Invoke-Gh
{
    $output = & gh @args --repo $repository
    if ($LASTEXITCODE -ne 0)
    {
        throw "gh $($args -join ' ') failed with exit code $LASTEXITCODE"
    }
    return $output
}

# --- Read and check every draft -------------------------------------------------------------

$publishedMap = Read-PublishedMap
$files = if (Test-Path -LiteralPath $DraftsDir -PathType Container)
{
    Get-ChildItem -LiteralPath $DraftsDir -Filter '*.md' -File | Sort-Object Name
}
$drafts = @($files | ForEach-Object { Read-Draft $_.FullName })
$draftIds = @($drafts | ForEach-Object { $_.Id })

$hasErrors = $false
foreach ($draft in $drafts)
{
    Test-Draft $draft $draftIds $publishedMap
    if ($draft.Errors.Count -gt 0)
    {
        $hasErrors = $true
        Write-Host "[$($draft.Id)]" -ForegroundColor Red
        foreach ($errorText in $draft.Errors)
        {
            Write-Host "  - $errorText"
        }
    }
}
if ($hasErrors)
{
    Write-Host 'Fix the drafts above (format: docs/issues.md, section 3). Nothing was published.' -ForegroundColor Red
    exit 1
}

$toPublish = @($drafts | Where-Object { -not $publishedMap.ContainsKey($_.Id) })
$alreadyPublished = @($drafts | Where-Object { $publishedMap.ContainsKey($_.Id) })
foreach ($draft in $alreadyPublished)
{
    Write-Host "skip $($draft.Id): already published as #$($publishedMap[$draft.Id])"
}
$ordered = @(Get-PublishOrder $toPublish)
Write-Host "$($drafts.Count) drafts checked, $($ordered.Count) to publish."

if ($DryRun)
{
    foreach ($draft in $ordered)
    {
        $dependsText = ''
        if ($draft.DependsOn.Count -gt 0)
        {
            $dependsText = " (after: $($draft.DependsOn -join ', '))"
        }
        Write-Host ("{0,-45} {1}" -f $draft.Id, ($draft.Labels -join ', '))
        Write-Host "    $($draft.Title)$dependsText"
    }
    if ($DeletePublished)
    {
        Write-Host 'With -DeletePublished, the published drafts would then be deleted.'
    }
    Write-Host 'Dry run: nothing was sent to GitHub.'
    exit 0
}

# --- Publish -------------------------------------------------------------------------------

if ($drafts.Count -eq 0)
{
    return
}

$originUrl = git -C $repoRoot remote get-url origin
if ($LASTEXITCODE -ne 0 -or $originUrl -notmatch '^(?:https://(?:[^/@\s]+@)?github\.com/|git@github\.com:|ssh://git@github\.com/)(?<owner>[a-z0-9-]+)/(?<repo>[a-z0-9_.-]+?)(?:\.git)?/?$')
{
    throw 'Set origin to the GitHub repository for this checkout before publishing.'
}
$repository = "github.com/$($Matches['owner'])/$($Matches['repo'])"
Write-Host "Publishing to $repository"

& gh auth status --hostname github.com | Out-Null
if ($LASTEXITCODE -ne 0)
{
    throw 'Authenticate the GitHub CLI before publishing.'
}

# Blockers given by number must exist on GitHub before anything is created
$numberDependencies = @($ordered | ForEach-Object { $_.DependsOn } | Where-Object { $_ -match '^\d+$' } | Sort-Object -Unique)
foreach ($number in $numberDependencies)
{
    Invoke-Gh issue view $number --json number | Out-Null
}

Write-Host 'Creating or updating labels...'
# Only the labels that are missing or different are written: rewriting every label at every run made the
# publication fail on a GitHub error while updating a label that had not changed (HTTP 500)
$existingLabels = @{}
$labelsJson = Invoke-Gh label list --limit 500 --json 'name,color,description'
foreach ($existing in (($labelsJson -join "`n") | ConvertFrom-Json))
{
    $existingLabels[$existing.name] = $existing
}

$writtenLabels = 0
foreach ($label in $labelDefinitions)
{
    $existing = $existingLabels[$label.Name]
    if ($null -ne $existing -and $existing.color -eq $label.Color -and $existing.description -eq $label.Description)
    {
        continue
    }

    Invoke-Gh label create $label.Name --color $label.Color --description (ConvertTo-NativeArgument $label.Description) --force | Out-Null
    $writtenLabels++
}
Write-Host "  $writtenLabels labels created or updated, $($labelDefinitions.Count - $writtenLabels) already up to date."

$bodyFile = Join-Path ([System.IO.Path]::GetTempPath()) ('issue-body-' + [guid]::NewGuid().ToString() + '.md')
$createdBodies = @{}
try
{
    foreach ($draft in $ordered)
    {
        $body = Resolve-References $draft.Body $publishedMap
        [System.IO.File]::WriteAllText($bodyFile, $body, $utf8NoBom)

        $arguments = @('issue', 'create', '--title', (ConvertTo-NativeArgument $draft.Title), '--body-file', $bodyFile)
        foreach ($label in $draft.Labels)
        {
            $arguments += @('--label', $label)
        }
        $url = (Invoke-Gh @arguments | Select-Object -Last 1).Trim()
        $number = [int]($url -replace '^.*/issues/(\d+)$', '$1')

        $publishedMap[$draft.Id] = $number
        $createdBodies[$draft.Id] = $body
        Save-PublishedMap $publishedMap
        Write-Host "#$number  $($draft.Id)"
    }

    # Bodies that referred to drafts published after them
    foreach ($draft in $ordered)
    {
        $body = Resolve-References $draft.Body $publishedMap
        if ($body -ne $createdBodies[$draft.Id])
        {
            [System.IO.File]::WriteAllText($bodyFile, $body, $utf8NoBom)
            Invoke-Gh issue edit $publishedMap[$draft.Id] --body-file $bodyFile | Out-Null
            Write-Host "updated references in #$($publishedMap[$draft.Id])"
        }
    }
}
finally
{
    if (Test-Path $bodyFile)
    {
        Remove-Item $bodyFile -Force
    }
}

if ($DeletePublished)
{
    # Only reached when every draft was published and every reference updated
    foreach ($draft in $drafts)
    {
        if ($publishedMap.ContainsKey($draft.Id))
        {
            Remove-Item (Join-Path $DraftsDir "$($draft.Id).md") -Force
            Write-Host "deleted draft $($draft.Id).md (#$($publishedMap[$draft.Id]))"
        }
    }
    Write-Host "Done. Map saved in $mapPath."
}
else
{
    Write-Host "Done. Map saved in $mapPath. Check the issues on GitHub, then delete the published drafts (or run again with -DeletePublished)."
}
