<#
.SYNOPSIS
Render deterministic timing and outcome summaries from MSTest TRX files.

.DESCRIPTION
ResultsPath accepts one or more TRX files or directories. Directories are
searched recursively. The summary joins UnitTestResult entries to UnitTest
definitions by testId, aggregates parameterized cases by method, and emits
Markdown without source paths or TRX codeBase metadata.

When OutputPath is omitted, Markdown is written to stdout. When OutputPath is
provided, one complete summary is appended in UTF-8 so an existing GitHub step
summary is preserved. Missing paths or paths containing no TRX files produce a
clear no-results summary and exit successfully. Malformed TRX input fails.

When -CrossRun is specified, each immediate child directory of each directory in
-ResultsPath is treated as one run (for example, downloaded gh run directories).
One invocation summarizes one platform's run directories; never mix Windows and
Linux runs in the same invocation (the script does not infer platform from TRX
machine names or paths). Run the script once with Windows run directories and
once with Linux run directories to compare platforms.

.EXAMPLE
pwsh -NoProfile -File ./eng/summarize-test-results.ps1 -ResultsPath ./artifacts/windows-runs -CrossRun

.EXAMPLE
pwsh -NoProfile -File ./eng/summarize-test-results.ps1 -ResultsPath ./artifacts/linux-runs -CrossRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string[]]$ResultsPath,

    [string]$OutputPath,

    [switch]$CrossRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

trap {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}

function ConvertTo-MarkdownCell {
    param([AllowEmptyString()][string]$Value)

    $sanitized = $Value.Replace('\', '\\').Replace('|', '\|')
    $sanitized = [System.Text.RegularExpressions.Regex]::Replace(
        $sanitized,
        '[\x00-\x1F\x7F]+',
        ' ')
    $sanitized = [System.Text.RegularExpressions.Regex]::Replace(
        $sanitized,
        '\s{2,}',
        ' ')
    $sanitized = $sanitized.Trim()
    if ([string]::IsNullOrEmpty($sanitized)) {
        return '(unnamed)'
    }

    $maximumCellLength = 240
    if ($sanitized.Length -gt $maximumCellLength) {
        $sanitized = $sanitized.Substring(0, $maximumCellLength - 3) + '...'
    }

    $sanitized = [System.Net.WebUtility]::HtmlEncode($sanitized)
    return $sanitized
}

function Format-Duration {
    param([long]$Ticks)

    $roundedMilliseconds = [Math]::Round(
        $Ticks / [double][TimeSpan]::TicksPerMillisecond,
        [MidpointRounding]::AwayFromZero)
    $text = [TimeSpan]::FromMilliseconds($roundedMilliseconds).ToString(
        'c',
        [System.Globalization.CultureInfo]::InvariantCulture)
    if ($text.Contains('.')) {
        $text = $text.TrimEnd('0').TrimEnd('.')
    }

    return $text
}

function Publish-Summary {
    param([Parameter(Mandatory)][string]$Markdown)

    if ([string]::IsNullOrWhiteSpace($OutputPath)) {
        [Console]::Out.WriteLine($Markdown)
        return
    }

    $canonicalOutputPath = [System.IO.Path]::GetFullPath($OutputPath)
    $outputDirectory = [System.IO.Path]::GetDirectoryName($canonicalOutputPath)
    if (-not [string]::IsNullOrEmpty($outputDirectory)) {
        [System.IO.Directory]::CreateDirectory($outputDirectory) | Out-Null
    }

    $prefix = if ([System.IO.File]::Exists($canonicalOutputPath) -and
                  [System.IO.FileInfo]::new($canonicalOutputPath).Length -gt 0) {
        [Environment]::NewLine
    }
    else {
        ''
    }
    $utf8WithoutBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::AppendAllText(
        $canonicalOutputPath,
        $prefix + $Markdown.TrimEnd() + [Environment]::NewLine,
        $utf8WithoutBom)
}

function Read-TrxCases {
    param([Parameter(Mandatory)][string]$Path)

    $settings = [System.Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $settings.IgnoreComments = $true

    $document = [System.Xml.XmlDocument]::new()
    $document.XmlResolver = $null
    $reader = $null
    try {
        $reader = [System.Xml.XmlReader]::Create($Path, $settings)
        $document.Load($reader)
    }
    catch {
        throw 'Malformed MSTest TRX input.'
    }
    finally {
        if ($null -ne $reader) {
            $reader.Dispose()
        }
    }

    if ($null -eq $document.DocumentElement -or
        $document.DocumentElement.LocalName -ne 'TestRun') {
        throw 'Input XML is not an MSTest TRX document.'
    }

    $definitions = [System.Collections.Generic.Dictionary[string, object]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($unitTest in $document.SelectNodes(
        "/*[local-name()='TestRun']/*[local-name()='TestDefinitions']/*[local-name()='UnitTest']")) {
        $testId = $unitTest.GetAttribute('id')
        $testMethodNodes = @($unitTest.SelectNodes("./*[local-name()='TestMethod']"))
        if ([string]::IsNullOrWhiteSpace($testId) -or $testMethodNodes.Count -ne 1) {
            throw 'Malformed MSTest TRX test definition.'
        }

        $className = $testMethodNodes[0].GetAttribute('className')
        $methodName = $testMethodNodes[0].GetAttribute('name')
        if ([string]::IsNullOrWhiteSpace($className) -or
            [string]::IsNullOrWhiteSpace($methodName)) {
            throw 'Malformed MSTest TRX test method definition.'
        }
        if ($definitions.ContainsKey($testId)) {
            throw 'Malformed MSTest TRX contains duplicate test definitions.'
        }

        $categories = [System.Collections.Generic.SortedSet[string]]::new(
            [System.StringComparer]::Ordinal)
        foreach ($categoryNode in $unitTest.SelectNodes(
            "./*[local-name()='TestCategory']/*[local-name()='TestCategoryItem']")) {
            $categoryName = $categoryNode.GetAttribute('TestCategory')
            if (-not [string]::IsNullOrWhiteSpace($categoryName)) {
                [void]$categories.Add($categoryName.Trim())
            }
        }

        $definitions.Add($testId, [pscustomobject]@{
            ClassName = $className
            MethodName = $methodName
            Categories = [string[]]@($categories)
        })
    }

    foreach ($result in $document.SelectNodes(
        "/*[local-name()='TestRun']/*[local-name()='Results']/*[local-name()='UnitTestResult']")) {
        $testId = $result.GetAttribute('testId')
        $outcome = $result.GetAttribute('outcome')
        if ([string]::IsNullOrWhiteSpace($testId) -or
            [string]::IsNullOrWhiteSpace($outcome) -or
            -not $definitions.ContainsKey($testId)) {
            throw 'Malformed MSTest TRX result cannot be joined to a test definition.'
        }

        [TimeSpan]$duration = [TimeSpan]::Zero
        $durationText = $result.GetAttribute('duration')
        if (-not [string]::IsNullOrWhiteSpace($durationText) -and
            -not [TimeSpan]::TryParse(
                $durationText,
                [System.Globalization.CultureInfo]::InvariantCulture,
                [ref]$duration)) {
            throw 'Malformed MSTest TRX result contains an invalid duration.'
        }
        if ($duration.Ticks -lt 0) {
            throw 'Malformed MSTest TRX result contains a negative duration.'
        }

        $definition = $definitions[$testId]
        [pscustomobject]@{
            ClassName = $definition.ClassName
            MethodName = $definition.MethodName
            Categories = $definition.Categories
            DurationTicks = $duration.Ticks
            Outcome = $outcome
        }
    }
}

function Get-TimingAggregates {
    param(
        [Parameter(Mandatory)][object[]]$Cases,
        [Parameter(Mandatory)][ValidateSet('Method', 'Class')][string]$GroupBy
    )

    $aggregates = [System.Collections.Generic.Dictionary[string, object]]::new(
        [System.StringComparer]::Ordinal)
    foreach ($testCase in $Cases) {
        $key = if ($GroupBy -eq 'Method') {
            $testCase.ClassName + [char]0 + $testCase.MethodName
        }
        else {
            $testCase.ClassName
        }
        $displayName = if ($GroupBy -eq 'Method') {
            $testCase.ClassName + '.' + $testCase.MethodName
        }
        else {
            $testCase.ClassName
        }

        if (-not $aggregates.ContainsKey($key)) {
            $aggregates.Add($key, [pscustomobject]@{
                DisplayName = $displayName
                SumTicks = [long]0
                CaseCount = 0
                MaxTicks = [long]0
            })
        }

        $aggregate = $aggregates[$key]
        $aggregate.SumTicks += $testCase.DurationTicks
        $aggregate.CaseCount++
        if ($testCase.DurationTicks -gt $aggregate.MaxTicks) {
            $aggregate.MaxTicks = $testCase.DurationTicks
        }
    }

    $ordered = [System.Collections.Generic.List[object]]::new()
    foreach ($aggregate in $aggregates.Values) {
        $ordered.Add($aggregate)
    }
    $ordered.Sort([System.Comparison[object]]{
        param($left, $right)

        $durationComparison = $right.SumTicks.CompareTo($left.SumTicks)
        if ($durationComparison -ne 0) {
            return $durationComparison
        }

        return [System.StringComparer]::Ordinal.Compare(
            $left.DisplayName,
            $right.DisplayName)
    })

    return $ordered
}

function Get-Median {
    param([double[]]$Values)

    if ($null -eq $Values -or $Values.Count -eq 0) {
        return 0.0
    }

    $sorted = [double[]]@($Values | Sort-Object)
    $count = $sorted.Count
    $mid = [int][Math]::Floor($count / 2)
    if ($count % 2 -eq 1) {
        return $sorted[$mid]
    }

    return ($sorted[$mid - 1] + $sorted[$mid]) / 2.0
}

function Format-Seconds {
    param([double]$Seconds)

    return $Seconds.ToString('0.0', [System.Globalization.CultureInfo]::InvariantCulture) + 's'
}

function Format-Count {
    param([double]$Value)

    if ([Math]::Abs($Value - [Math]::Round($Value)) -lt 1e-9) {
        return ([long][Math]::Round($Value)).ToString([System.Globalization.CultureInfo]::InvariantCulture)
    }

    return $Value.ToString('0.0', [System.Globalization.CultureInfo]::InvariantCulture)
}

function Publish-CrossRunSummary {
    param(
        [Parameter(Mandatory)][string[]]$InputPaths,
        [Parameter(Mandatory)][System.StringComparer]$PathComparer,
        [Parameter(Mandatory)][string]$NoResultsMarkdown,
        [string]$SummaryOutputPath
    )

    $runs = [System.Collections.Generic.List[object]]::new()
    $allTrxPaths = [System.Collections.Generic.List[string]]::new()
    $seenRunDirs = [System.Collections.Generic.HashSet[string]]::new($PathComparer)

    foreach ($candidatePath in $InputPaths) {
        if ([string]::IsNullOrWhiteSpace($candidatePath) -or
            -not (Test-Path -LiteralPath $candidatePath)) {
            continue
        }

        $item = Get-Item -LiteralPath $candidatePath
        if (-not $item.PSIsContainer) {
            continue
        }

        foreach ($childDir in @(Get-ChildItem -LiteralPath $item.FullName -Directory | Sort-Object Name)) {
            $fullChildDir = [System.IO.Path]::GetFullPath($childDir.FullName)
            if (-not $seenRunDirs.Add($fullChildDir)) {
                continue
            }

            $runTrxSet = [System.Collections.Generic.HashSet[string]]::new($PathComparer)
            foreach ($file in Get-ChildItem -LiteralPath $fullChildDir -File -Recurse) {
                if ([System.IO.Path]::GetExtension($file.Name).Equals(
                        '.trx',
                        [System.StringComparison]::OrdinalIgnoreCase)) {
                    [void]$runTrxSet.Add([System.IO.Path]::GetFullPath($file.FullName))
                }
            }

            if ($runTrxSet.Count -eq 0) {
                continue
            }

            $runTrxList = [System.Collections.Generic.List[string]]::new()
            foreach ($p in $runTrxSet) {
                $runTrxList.Add($p)
                $allTrxPaths.Add($p)
            }
            $runTrxList.Sort($PathComparer)
            $runs.Add([pscustomobject]@{
                Name = $childDir.Name
                TrxFiles = $runTrxList
            })
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($SummaryOutputPath)) {
        $canonicalOutputPath = [System.IO.Path]::GetFullPath($SummaryOutputPath)
        foreach ($trxPath in $allTrxPaths) {
            if ($PathComparer.Equals($canonicalOutputPath, $trxPath)) {
                throw 'OutputPath must not overwrite or append to an input TRX file.'
            }
        }
    }

    if ($runs.Count -eq 0) {
        Publish-Summary -Markdown $NoResultsMarkdown
        return
    }

    $notExecutedOutcomes = @('NOTEXECUTED', 'SKIPPED', 'INCONCLUSIVE', 'PENDING')
    $allCategories = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    $allClasses = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
    $allMethods = [System.Collections.Generic.Dictionary[string, string]]::new([System.StringComparer]::Ordinal)
    $runSummaries = [System.Collections.Generic.List[object]]::new()
    $totalCaseCount = 0

    foreach ($run in $runs) {
        $executedCount = 0
        $notExecutedCount = 0
        $sumTicks = [long]0
        $catTicks = [System.Collections.Generic.Dictionary[string, long]]::new([System.StringComparer]::Ordinal)
        $catCounts = [System.Collections.Generic.Dictionary[string, int]]::new([System.StringComparer]::Ordinal)
        $classTicks = [System.Collections.Generic.Dictionary[string, long]]::new([System.StringComparer]::Ordinal)
        $classCounts = [System.Collections.Generic.Dictionary[string, int]]::new([System.StringComparer]::Ordinal)
        $methodRowTicks = [System.Collections.Generic.Dictionary[string, System.Collections.Generic.List[double]]]::new(
            [System.StringComparer]::Ordinal)

        foreach ($trxFile in $run.TrxFiles) {
            foreach ($testCase in @(Read-TrxCases -Path $trxFile)) {
                $totalCaseCount++
                $upperOutcome = $testCase.Outcome.ToUpperInvariant()
                if ($upperOutcome -in $notExecutedOutcomes) {
                    $notExecutedCount++
                    continue
                }

                $executedCount++
                $sumTicks += $testCase.DurationTicks

                $caseCategories = if ($null -ne $testCase.Categories -and $testCase.Categories.Count -gt 0) {
                    $testCase.Categories
                }
                else {
                    @('(none)')
                }
                foreach ($cat in $caseCategories) {
                    [void]$allCategories.Add($cat)
                    $prevTicks = if ($catTicks.ContainsKey($cat)) { $catTicks[$cat] } else { [long]0 }
                    $catTicks[$cat] = $prevTicks + $testCase.DurationTicks
                    $prevCount = if ($catCounts.ContainsKey($cat)) { $catCounts[$cat] } else { 0 }
                    $catCounts[$cat] = $prevCount + 1
                }

                [void]$allClasses.Add($testCase.ClassName)
                $prevClassTicks = if ($classTicks.ContainsKey($testCase.ClassName)) { $classTicks[$testCase.ClassName] } else { [long]0 }
                $classTicks[$testCase.ClassName] = $prevClassTicks + $testCase.DurationTicks
                $prevClassCount = if ($classCounts.ContainsKey($testCase.ClassName)) { $classCounts[$testCase.ClassName] } else { 0 }
                $classCounts[$testCase.ClassName] = $prevClassCount + 1

                $methodKey = $testCase.ClassName + [char]0 + $testCase.MethodName
                if (-not $allMethods.ContainsKey($methodKey)) {
                    $allMethods.Add($methodKey, $testCase.ClassName + '.' + $testCase.MethodName)
                }
                if (-not $methodRowTicks.ContainsKey($methodKey)) {
                    $methodRowTicks.Add($methodKey, [System.Collections.Generic.List[double]]::new())
                }
                $methodRowTicks[$methodKey].Add($testCase.DurationTicks / [double][TimeSpan]::TicksPerSecond)
            }
        }

        $runSummaries.Add([pscustomobject]@{
            ExecutedCount = $executedCount
            NotExecutedCount = $notExecutedCount
            SumSeconds = $sumTicks / [double][TimeSpan]::TicksPerSecond
            CatTicks = $catTicks
            CatCounts = $catCounts
            ClassTicks = $classTicks
            ClassCounts = $classCounts
            MethodRowTicks = $methodRowTicks
        })
    }

    if ($totalCaseCount -eq 0) {
        Publish-Summary -Markdown $NoResultsMarkdown
        return
    }

    $medianExecuted = Get-Median ([double[]]@($runSummaries | ForEach-Object { [double]$_.ExecutedCount }))
    $medianNotExecuted = Get-Median ([double[]]@($runSummaries | ForEach-Object { [double]$_.NotExecutedCount }))
    $medianSumSeconds = Get-Median ([double[]]@($runSummaries | ForEach-Object { $_.SumSeconds }))

    $categoryRows = [System.Collections.Generic.List[object]]::new()
    foreach ($cat in $allCategories) {
        $runSums = [double[]]@($runSummaries | ForEach-Object {
            if ($_.CatTicks.ContainsKey($cat)) { $_.CatTicks[$cat] / [double][TimeSpan]::TicksPerSecond } else { 0.0 }
        })
        $runCounts = [double[]]@($runSummaries | ForEach-Object {
            if ($_.CatCounts.ContainsKey($cat)) { [double]$_.CatCounts[$cat] } else { 0.0 }
        })
        $categoryRows.Add([pscustomobject]@{
            Name = $cat
            MedianSumSeconds = Get-Median $runSums
            MedianCases = Get-Median $runCounts
        })
    }
    $categoryRows.Sort([System.Comparison[object]]{
        param($left, $right)
        $cmp = $right.MedianSumSeconds.CompareTo($left.MedianSumSeconds)
        if ($cmp -ne 0) { return $cmp }
        return [System.StringComparer]::Ordinal.Compare($left.Name, $right.Name)
    })

    $classRows = [System.Collections.Generic.List[object]]::new()
    foreach ($cls in $allClasses) {
        $runSums = [double[]]@($runSummaries | ForEach-Object {
            if ($_.ClassTicks.ContainsKey($cls)) { $_.ClassTicks[$cls] / [double][TimeSpan]::TicksPerSecond } else { 0.0 }
        })
        $runCounts = [double[]]@($runSummaries | ForEach-Object {
            if ($_.ClassCounts.ContainsKey($cls)) { [double]$_.ClassCounts[$cls] } else { 0.0 }
        })
        $classRows.Add([pscustomobject]@{
            Name = $cls
            MedianSumSeconds = Get-Median $runSums
            MedianCases = Get-Median $runCounts
        })
    }
    $classRows.Sort([System.Comparison[object]]{
        param($left, $right)
        $cmp = $right.MedianSumSeconds.CompareTo($left.MedianSumSeconds)
        if ($cmp -ne 0) { return $cmp }
        return [System.StringComparer]::Ordinal.Compare($left.Name, $right.Name)
    })

    $methodRows = [System.Collections.Generic.List[object]]::new()
    foreach ($entry in $allMethods.GetEnumerator()) {
        $key = $entry.Key
        $displayName = $entry.Value
        $runSums = [System.Collections.Generic.List[double]]::new()
        $runCounts = [System.Collections.Generic.List[double]]::new()
        $perRowMedians = [System.Collections.Generic.List[double]]::new()
        foreach ($rs in $runSummaries) {
            if ($rs.MethodRowTicks.ContainsKey($key) -and $rs.MethodRowTicks[$key].Count -gt 0) {
                $rowSecs = [double[]]@($rs.MethodRowTicks[$key])
                $runSum = 0.0
                foreach ($v in $rowSecs) { $runSum += $v }
                $runSums.Add($runSum)
                $runCounts.Add([double]$rowSecs.Count)
                $perRowMedians.Add((Get-Median $rowSecs))
            }
            else {
                $runSums.Add(0.0)
                $runCounts.Add(0.0)
            }
        }
        $medSum = Get-Median ([double[]]@($runSums))
        $medRows = Get-Median ([double[]]@($runCounts))
        $medPerRow = Get-Median ([double[]]@($perRowMedians))
        $methodRows.Add([pscustomobject]@{
            Name = $displayName
            MedianRows = $medRows
            MedianPerRowSeconds = $medPerRow
            MedianSumSeconds = $medSum
        })
    }
    $methodRows.Sort([System.Comparison[object]]{
        param($left, $right)
        $cmp = $right.MedianSumSeconds.CompareTo($left.MedianSumSeconds)
        if ($cmp -ne 0) { return $cmp }
        return [System.StringComparer]::Ordinal.Compare($left.Name, $right.Name)
    })

    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('## Cross-run test timing summary')
    $lines.Add('')
    $lines.Add('| Runs | Median executed | Median NotExecuted | Median summed duration |')
    $lines.Add('| ---: | ---: | ---: | ---: |')
    $lines.Add("| $($runs.Count) | $(Format-Count $medianExecuted) | $(Format-Count $medianNotExecuted) | $(Format-Seconds $medianSumSeconds) |")
    $lines.Add('')
    $lines.Add('### TestCategory medians')
    $lines.Add('')
    $lines.Add('| TestCategory | Median sum | Median cases |')
    $lines.Add('| --- | ---: | ---: |')
    foreach ($row in $categoryRows) {
        $lines.Add(
            "| $(ConvertTo-MarkdownCell $row.Name) | " +
            "$(Format-Seconds $row.MedianSumSeconds) | $(Format-Count $row.MedianCases) |")
    }
    $lines.Add('')
    $lines.Add('### Top 15 slowest classes (cross-run median)')
    $lines.Add('')
    $lines.Add('| Class | Median sum | Median cases |')
    $lines.Add('| --- | ---: | ---: |')
    foreach ($row in @($classRows | Select-Object -First 15)) {
        $lines.Add(
            "| $(ConvertTo-MarkdownCell $row.Name) | " +
            "$(Format-Seconds $row.MedianSumSeconds) | $(Format-Count $row.MedianCases) |")
    }
    $lines.Add('')
    $lines.Add('### Top 15 slowest methods (cross-run median)')
    $lines.Add('')
    $lines.Add('| Method | Rows x median per-row s = summed | Median sum |')
    $lines.Add('| --- | --- | ---: |')
    foreach ($row in @($methodRows | Select-Object -First 15)) {
        $breakdown = "$(Format-Count $row.MedianRows) x $(Format-Seconds $row.MedianPerRowSeconds) = $(Format-Seconds $row.MedianSumSeconds)"
        $lines.Add(
            "| $(ConvertTo-MarkdownCell $row.Name) | " +
            "$breakdown | $(Format-Seconds $row.MedianSumSeconds) |")
    }

    Publish-Summary -Markdown ($lines -join [Environment]::NewLine)
}

$noResultsMarkdown = @'
## Test timing summary

No MSTest TRX results were found. The test command may have exited before result generation.
'@

$pathComparer = if ([System.IO.Path]::DirectorySeparatorChar -eq '\') {
    [System.StringComparer]::OrdinalIgnoreCase
}
else {
    [System.StringComparer]::Ordinal
}

if ($CrossRun) {
    Publish-CrossRunSummary `
        -InputPaths $ResultsPath `
        -PathComparer $pathComparer `
        -NoResultsMarkdown $noResultsMarkdown `
        -SummaryOutputPath $OutputPath
    exit 0
}
$discoveredPaths = [System.Collections.Generic.HashSet[string]]::new($pathComparer)
foreach ($candidatePath in $ResultsPath) {
    if ([string]::IsNullOrWhiteSpace($candidatePath) -or
        -not (Test-Path -LiteralPath $candidatePath)) {
        continue
    }

    $item = Get-Item -LiteralPath $candidatePath
    if ($item.PSIsContainer) {
        foreach ($file in Get-ChildItem -LiteralPath $item.FullName -File -Recurse) {
            if ([System.IO.Path]::GetExtension($file.Name).Equals(
                    '.trx',
                    [System.StringComparison]::OrdinalIgnoreCase)) {
                [void]$discoveredPaths.Add([System.IO.Path]::GetFullPath($file.FullName))
            }
        }
    }
    elseif ([System.IO.Path]::GetExtension($item.Name).Equals(
            '.trx',
            [System.StringComparison]::OrdinalIgnoreCase)) {
        [void]$discoveredPaths.Add([System.IO.Path]::GetFullPath($item.FullName))
    }
}

$trxFiles = [System.Collections.Generic.List[string]]::new()
foreach ($path in $discoveredPaths) {
    $trxFiles.Add($path)
}
$trxFiles.Sort($pathComparer)

if (-not [string]::IsNullOrWhiteSpace($OutputPath)) {
    $canonicalOutputPath = [System.IO.Path]::GetFullPath($OutputPath)
    foreach ($trxPath in $trxFiles) {
        if ($pathComparer.Equals($canonicalOutputPath, $trxPath)) {
            throw 'OutputPath must not overwrite or append to an input TRX file.'
        }
    }
}

if ($trxFiles.Count -eq 0) {
    Publish-Summary -Markdown $noResultsMarkdown
    exit 0
}

$testCases = [System.Collections.Generic.List[object]]::new()
foreach ($trxFile in $trxFiles) {
    foreach ($testCase in @(Read-TrxCases -Path $trxFile)) {
        $testCases.Add($testCase)
    }
}

if ($testCases.Count -eq 0) {
    Publish-Summary -Markdown $noResultsMarkdown
    exit 0
}

$passedCount = 0
$failedCount = 0
$skippedCount = 0
$otherCount = 0
$totalTicks = [long]0
foreach ($testCase in $testCases) {
    $totalTicks += $testCase.DurationTicks
    switch ($testCase.Outcome.ToUpperInvariant()) {
        'PASSED' {
            $passedCount++
        }
        { $_ -in @('FAILED', 'ERROR', 'TIMEOUT', 'ABORTED', 'NOTRUNNABLE', 'DISCONNECTED') } {
            $failedCount++
        }
        { $_ -in @('NOTEXECUTED', 'SKIPPED', 'INCONCLUSIVE', 'PENDING') } {
            $skippedCount++
        }
        default {
            $otherCount++
        }
    }
}

$methodAggregates = @(Get-TimingAggregates -Cases @($testCases) -GroupBy Method)
$classAggregates = @(Get-TimingAggregates -Cases @($testCases) -GroupBy Class)
$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add('## Test timing summary')
$lines.Add('')
$lines.Add('| Total cases | Passed | Failed | Skipped | Other | Summed duration |')
$lines.Add('| ---: | ---: | ---: | ---: | ---: | ---: |')
$lines.Add("| $($testCases.Count) | $passedCount | $failedCount | $skippedCount | $otherCount | $(Format-Duration $totalTicks) |")
$lines.Add('')
$lines.Add('### Top 15 slowest methods')
$lines.Add('')
$lines.Add('| Method | Sum duration | Cases | Max duration |')
$lines.Add('| --- | ---: | ---: | ---: |')
foreach ($aggregate in @($methodAggregates | Select-Object -First 15)) {
    $lines.Add(
        "| $(ConvertTo-MarkdownCell $aggregate.DisplayName) | " +
        "$(Format-Duration $aggregate.SumTicks) | $($aggregate.CaseCount) | " +
        "$(Format-Duration $aggregate.MaxTicks) |")
}
$lines.Add('')
$lines.Add('### Top 15 slowest classes')
$lines.Add('')
$lines.Add('| Class | Sum duration | Cases | Max duration |')
$lines.Add('| --- | ---: | ---: | ---: |')
foreach ($aggregate in @($classAggregates | Select-Object -First 15)) {
    $lines.Add(
        "| $(ConvertTo-MarkdownCell $aggregate.DisplayName) | " +
        "$(Format-Duration $aggregate.SumTicks) | $($aggregate.CaseCount) | " +
        "$(Format-Duration $aggregate.MaxTicks) |")
}

Publish-Summary -Markdown ($lines -join [Environment]::NewLine)
