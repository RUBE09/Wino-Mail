#requires -Version 7.2
<#
.SYNOPSIS
把 Backup-AgentMail.ps1 生成的快照校验后还原到新的空目标目录。

.DESCRIPTION
校验快照 manifest.json 和 data\ 下的文件，然后还原到一个必须不存在的目标目录。
目标目录的上级目录必须已存在；脚本拒绝覆盖或复用任何已有路径，不写入正在使用的 LocalState。
校验清单格式、文件数和总大小、路径白名单、重复路径、文件长度、SHA-256、越界路径、
重解析点（符号链接、目录联接等）以及主数据库 Wino210.db 是否存在。
根文件白名单包含 Wino210.db、SQLite sidecar 以及可选的 agent-automation-state.json；
旧快照若不含 agent-automation-state.json 仍可正常校验和还原。除白名单外，根目录中的其他 JSON 文件
（以及 secure\ 目录）都会被拒绝，符号链接、目录联接和其他重解析点也始终被拒绝。
文件先写入目标同级的 .AgentMail-Restore-*.partial 暂存目录并再次校验，全部通过后原子重命名为目标目录；
失败时清理本次暂存目录，不发布部分结果。
目标目录最终直接包含 Wino210.db、SQLite sidecar、Mime\、CalendarAttachments\，以及在快照中存在时的
agent-automation-state.json（即快照 data\ 的内容），不包含 manifest.json。用于检查或手工恢复；
恢复到 LocalState 前必须先完全退出应用并另行备份现有 LocalState。

.NOTES
隐私与自动运行规则
- 还原产物是未加密、未压缩的原始文件副本。Wino210.db、Mime\ 和 CalendarAttachments\ 可能包含
  邮件元数据、主题、正文、附件、联系人、日历、待办和账户地址等敏感数据。
- agent-automation-state.json 是来自 LocalState 根目录的明文 JSON，可能包含已保存自动规则的筛选关键词、
  发件人、分类、待办与已完成邮件的主题和账户等元数据，以及规则的自动运行标志（AutoRun）。该标志为真时，
  应用可能自动对匹配的收件箱邮件执行规则并生成待办；从旧快照恢复后请检查并确认该自动运行标志。
- 快照及还原目录都应按敏感数据保管，限制访问权限，不要上传到共享位置或公开网络存储。
- 脚本不会读取或还原 secure\ 等凭据库，也不会把邮件内容或 agent-automation-state.json 的内容输出到控制台；
  恢复后通常需要重新登录或验证账号。

.PARAMETER SnapshotDirectory
必填。Backup-AgentMail.ps1 生成的快照目录，包含 manifest.json 和 data\。

.PARAMETER DestinationDirectory
必填。还原目标目录，必须不存在且上级目录已存在。脚本不会覆盖或清空已有目录。

.EXAMPLE
pwsh -NoProfile -File .\scripts\development\windows\Restore-AgentMail.ps1 -SnapshotDirectory D:\Backups\AgentMail\AgentMail-Backup-20261219-120000Z-0123456789ab -DestinationDirectory C:\temp\agentmail-restore
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [Alias('Snapshot', 'SnapshotDir', 'SnapshotPath')]
    [ValidateNotNullOrEmpty()]
    [string]$SnapshotDirectory,

    [Parameter(Mandatory = $true)]
    [Alias('Destination', 'DestinationDir', 'DestinationPath', 'Dest')]
    [ValidateNotNullOrEmpty()]
    [string]$DestinationDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:MainDatabaseName = 'Wino210.db'
$script:DataDirectoryName = 'data'
$script:DataSubdirectories = @('Mime', 'CalendarAttachments')
$script:RootAllowedFiles = @(
    'Wino210.db',
    'Wino210.db-wal',
    'Wino210.db-shm',
    'Wino210.db-journal',
    'agent-automation-state.json'
)
$script:CopyBufferSize = 1MB

function Resolve-FullPath {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$BasePath
    )

    if ([string]::IsNullOrWhiteSpace($Path)) { throw '路径不能为空。' }
    try {
        return [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path, $BasePath))
    } catch {
        throw "路径无效：$Path（$($_.Exception.Message)）"
    }
}

function Test-PathSameOrWithin {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$ParentPath,
        [Parameter(Mandatory = $true)][string]$ChildPath
    )

    $parent = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ParentPath))
    $child = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ChildPath))
    if ([string]::Equals($parent, $child, [StringComparison]::OrdinalIgnoreCase)) { return $true }

    $separator = [string][IO.Path]::DirectorySeparatorChar
    $prefix = if ($parent.EndsWith($separator, [StringComparison]::Ordinal) -or $parent.EndsWith('/')) { $parent } else { $parent + $separator }
    return $child.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
}

function Test-PathEntryExists {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][string]$Path)

    try {
        [void][IO.File]::GetAttributes($Path)
        return $true
    } catch [System.IO.FileNotFoundException] {
        return $false
    } catch [System.IO.DirectoryNotFoundException] {
        return $false
    }
}

function Assert-SafePathChain {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Label,
        [switch]$RequireExistingDirectory
    )

    $current = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    $isLeaf = $true
    while (-not [string]::IsNullOrEmpty($current)) {
        $attributes = $null
        $exists = $false
        try {
            $attributes = [IO.File]::GetAttributes($current)
            $exists = $true
        } catch [System.IO.FileNotFoundException] {
            $exists = $false
        } catch [System.IO.DirectoryNotFoundException] {
            $exists = $false
        }

        if ($exists) {
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "拒绝使用包含符号链接、目录联接或其他重解析点的$Label：$current"
            }
            if (($attributes -band [IO.FileAttributes]::Directory) -eq 0) {
                if ($isLeaf) {
                    throw "${Label}必须是目录，但实际是文件：$current"
                }
                throw "$Label 的上级路径不是目录：$current"
            }
        } elseif ($isLeaf -and $RequireExistingDirectory) {
            throw "${Label}不存在或不是目录：$current"
        }

        $parent = [IO.Path]::GetDirectoryName($current)
        if ([string]::IsNullOrEmpty($parent) -or [string]::Equals($parent, $current, [StringComparison]::OrdinalIgnoreCase)) { break }
        $current = $parent
        $isLeaf = $false
    }
}

function Get-RequiredProperty {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][AllowNull()][object]$Object,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Context
    )

    if ($null -eq $Object -or $Object -isnot [System.Management.Automation.PSCustomObject]) {
        throw "清单中的${Context}不是对象。"
    }
    $property = $null
    $matchCount = 0
    foreach ($candidate in $Object.PSObject.Properties) {
        if ($candidate.Name -ceq $Name) {
            $property = $candidate
            $matchCount++
        }
    }
    if ($matchCount -eq 0) {
        throw "清单缺少字段：$Context$Name"
    }
    if ($matchCount -gt 1) {
        throw "清单包含重复字段：$Context$Name"
    }
    return $property
}

function ConvertTo-NonNegativeInt64 {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][AllowNull()][object]$Value,
        [Parameter(Mandatory = $true)][string]$Name
    )

    if ($null -eq $Value) { throw "清单字段 $Name 不能为空。" }
    $typeCode = [Type]::GetTypeCode($Value.GetType())
    if ($typeCode -ne [System.TypeCode]::SByte -and
        $typeCode -ne [System.TypeCode]::Byte -and
        $typeCode -ne [System.TypeCode]::Int16 -and
        $typeCode -ne [System.TypeCode]::UInt16 -and
        $typeCode -ne [System.TypeCode]::Int32 -and
        $typeCode -ne [System.TypeCode]::UInt32 -and
        $typeCode -ne [System.TypeCode]::Int64 -and
        $typeCode -ne [System.TypeCode]::UInt64) {
        throw "清单字段 $Name 必须是整数。"
    }
    try {
        $result = [Convert]::ToInt64($Value)
    } catch {
        throw "清单字段 $Name 超出范围。"
    }
    if ($result -lt 0) { throw "清单字段 $Name 不能为负数。" }
    return $result
}

function Get-StringProperty {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][AllowNull()][object]$Object,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Context
    )

    $property = Get-RequiredProperty -Object $Object -Name $Name -Context $Context
    if ($null -eq $property.Value -or $property.Value -isnot [string]) {
        throw "清单字段 $($Context)$Name 必须是字符串。"
    }
    return [string]$property.Value
}

function Get-NonNegativeInt64Property {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][AllowNull()][object]$Object,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Context
    )

    $property = Get-RequiredProperty -Object $Object -Name $Name -Context $Context
    return ConvertTo-NonNegativeInt64 -Value $property.Value -Name ($Context + $Name)
}

function Assert-ValidManifestPath {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][AllowNull()][object]$Path,
        [Parameter(Mandatory = $true)][string]$Context
    )

    if ($null -eq $Path -or $Path -isnot [string] -or [string]::IsNullOrEmpty([string]$Path)) {
        throw "$Context 必须是非空字符串。"
    }
    $text = [string]$Path
    if ($text.Contains('\')) { throw "$Context 不能包含反斜杠：$text" }
    if ($text.StartsWith('/') -or $text.EndsWith('/') -or $text.Contains('//')) {
        throw "$Context 格式无效：$text"
    }

    $segments = $text.Split([char]'/')
    if ($segments.Count -lt 2) { throw "$Context 路径无效：$text" }
    if ($segments[0] -cne $script:DataDirectoryName) { throw "$Context 不在 data 目录白名单内：$text" }

    $invalidChars = [IO.Path]::GetInvalidFileNameChars()
    foreach ($segment in $segments) {
        if ([string]::IsNullOrEmpty($segment) -or $segment -eq '.' -or $segment -eq '..') {
            throw "$Context 包含空路径段或遍历段：$text"
        }
        if ($segment.EndsWith('.') -or $segment.EndsWith(' ')) {
            throw "$Context 包含无效路径段：$text"
        }
        if ($segment -match '^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9\u00b9\u00b2\u00b3]|LPT[1-9\u00b9\u00b2\u00b3])(\..*)?$') {
            throw "$Context 包含 Windows 保留名称：$text"
        }
        foreach ($invalid in $invalidChars) {
            if ($segment.IndexOf($invalid) -ge 0) {
                throw "$Context 包含非法字符：$text"
            }
        }
    }

    if ($segments.Count -eq 2) {
        if ($script:RootAllowedFiles -cnotcontains $segments[1]) {
            throw "$Context 不在允许的根文件白名单内：$text"
        }
    } else {
        if ($script:DataSubdirectories -cnotcontains $segments[1]) {
            throw "$Context 不在允许的数据目录白名单内：$text"
        }
    }
    return $text
}

function Add-SnapshotFiles {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$DataRoot,
        [Parameter(Mandatory = $true)][Collections.Generic.Dictionary[string, string]]$Files
    )

    $pending = [Collections.Generic.Stack[object]]::new()
    $pending.Push([pscustomobject]@{ FullPath = $DataRoot; RelativePath = $script:DataDirectoryName })
    while ($pending.Count -gt 0) {
        $current = $pending.Pop()
        foreach ($child in @([IO.Directory]::EnumerateFileSystemEntries([string]$current.FullPath))) {
            $name = [IO.Path]::GetFileName($child)
            $relative = [string]$current.RelativePath + '/' + $name
            $attributes = [IO.File]::GetAttributes($child)
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "拒绝快照中的符号链接、目录联接或其他重解析点：$relative"
            }
            if (($attributes -band [IO.FileAttributes]::Directory) -ne 0) {
                if (([string]$current.RelativePath) -ceq $script:DataDirectoryName) {
                    if ($script:DataSubdirectories -cnotcontains $name) {
                        throw "快照 data 目录包含不允许的子目录：$relative"
                    }
                }
                $pending.Push([pscustomobject]@{ FullPath = $child; RelativePath = $relative })
            } else {
                $manifestPath = Assert-ValidManifestPath -Path $relative -Context '快照文件'
                if ($Files.ContainsKey($manifestPath)) {
                    throw "快照包含重复文件：$manifestPath"
                }
                $Files.Add($manifestPath, $child)
            }
        }
    }
}

function Join-WithinRoot {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$RelativePath
    )

    $rootFull = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Root))
    $candidate = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::Combine($rootFull, $RelativePath)))
    if ([string]::Equals($rootFull, $candidate, [StringComparison]::OrdinalIgnoreCase) -or
        -not (Test-PathSameOrWithin -ParentPath $rootFull -ChildPath $candidate)) {
        throw "路径越出根目录：$RelativePath"
    }
    return $candidate
}

function Get-FileSha256 {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][string]$Path)

    $stream = [IO.FileStream]::new(
        $Path,
        [IO.FileMode]::Open,
        [IO.FileAccess]::Read,
        [IO.FileShare]::Read,
        $script:CopyBufferSize,
        [IO.FileOptions]::SequentialScan)
    try {
        $hashBytes = [Security.Cryptography.SHA256]::HashData($stream)
    } finally {
        $stream.Dispose()
    }
    return [Convert]::ToHexString($hashBytes).ToLowerInvariant()
}

function Copy-VerifiedFile {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][object]$Entry,
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$DestinationRoot
    )

    $sourceInfo = [IO.FileInfo]::new($SourcePath)
    if (-not $sourceInfo.Exists) { throw "快照文件不存在：$($Entry.Path)" }
    if (($sourceInfo.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "拒绝快照中的重解析点：$($Entry.Path)"
    }
    if ([long]$sourceInfo.Length -ne [long]$Entry.Size) {
        throw "快照文件长度与清单不一致：$($Entry.Path)"
    }
    $beforeLength = [long]$sourceInfo.Length
    $beforeWriteTicks = [long]$sourceInfo.LastWriteTimeUtc.Ticks

    $destinationFull = Join-WithinRoot -Root $DestinationRoot -RelativePath ([string]$Entry.RelativePath)
    $destinationDirectory = [IO.Path]::GetDirectoryName($destinationFull)
    if (-not [IO.Directory]::Exists($destinationDirectory)) {
        [IO.Directory]::CreateDirectory($destinationDirectory) | Out-Null
    }

    $bytesCopied = [long]0
    $hash = $null
    $incremental = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
    try {
        $sourceStream = [IO.FileStream]::new(
            $SourcePath,
            [IO.FileMode]::Open,
            [IO.FileAccess]::Read,
            [IO.FileShare]::Read,
            $script:CopyBufferSize,
            [IO.FileOptions]::SequentialScan)
        try {
            $destinationStream = [IO.FileStream]::new(
                $destinationFull,
                [IO.FileMode]::CreateNew,
                [IO.FileAccess]::Write,
                [IO.FileShare]::None,
                $script:CopyBufferSize,
                [IO.FileOptions]::SequentialScan)
            try {
                $bufferSize = [int][Math]::Min([long]$script:CopyBufferSize, [Math]::Max([long]1, [long]$Entry.Size))
                $buffer = [byte[]]::new($bufferSize)
                while (($read = $sourceStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                    $incremental.AppendData($buffer, 0, $read)
                    $destinationStream.Write($buffer, 0, $read)
                    $bytesCopied += $read
                }
                $destinationStream.Flush($true)
            } finally {
                $destinationStream.Dispose()
            }
        } finally {
            $sourceStream.Dispose()
        }
        $hash = [Convert]::ToHexString($incremental.GetHashAndReset()).ToLowerInvariant()
    } finally {
        $incremental.Dispose()
    }

    if ($bytesCopied -ne [long]$Entry.Size) {
        throw "读取快照文件长度不一致：$($Entry.Path)"
    }
    if ($hash -cne [string]$Entry.Sha256) {
        throw "SHA-256 校验失败：$($Entry.Path)"
    }

    $afterInfo = [IO.FileInfo]::new($SourcePath)
    if (-not $afterInfo.Exists -or
        ($afterInfo.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
        [long]$afterInfo.Length -ne $beforeLength -or
        [long]$afterInfo.LastWriteTimeUtc.Ticks -ne $beforeWriteTicks) {
        throw "快照文件在恢复期间发生变化：$($Entry.Path)"
    }

    $stagedInfo = [IO.FileInfo]::new($destinationFull)
    if (-not $stagedInfo.Exists -or [long]$stagedInfo.Length -ne [long]$Entry.Size) {
        throw "暂存文件长度校验失败：$($Entry.Path)"
    }
    $stagedHash = Get-FileSha256 -Path $destinationFull
    if ($stagedHash -cne [string]$Entry.Sha256) {
        throw "暂存文件 SHA-256 校验失败：$($Entry.Path)"
    }

    return $bytesCopied
}

function Remove-OwnStaging {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$ParentDirectory
    )

    $fullPath = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    $parentFull = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($ParentDirectory))
    if ([string]::Equals($fullPath, $parentFull, [StringComparison]::OrdinalIgnoreCase) -or
        -not (Test-PathSameOrWithin -ParentPath $parentFull -ChildPath $fullPath)) {
        throw "拒绝清理目标目录之外的路径：$fullPath"
    }

    $leafName = [IO.Path]::GetFileName($fullPath)
    if (-not $leafName.StartsWith('.AgentMail-Restore-', [StringComparison]::Ordinal) -or
        -not $leafName.EndsWith('.partial', [StringComparison]::Ordinal)) {
        throw "拒绝清理非本脚本创建的目录：$fullPath"
    }

    if ([IO.Directory]::Exists($fullPath)) {
        $attributes = [IO.File]::GetAttributes($fullPath)
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "拒绝清理重解析点：$fullPath"
        }
        [IO.Directory]::Delete($fullPath, $true)
    } elseif ([IO.File]::Exists($fullPath)) {
        throw "临时路径不是目录：$fullPath"
    }
}

if (-not $IsWindows) {
    throw '此脚本仅支持 Windows 上的 PowerShell 7。'
}

$basePath = (Get-Location).ProviderPath
$snapshotRoot = Resolve-FullPath -Path $SnapshotDirectory -BasePath $basePath
$destinationRoot = Resolve-FullPath -Path $DestinationDirectory -BasePath $basePath

if (-not [IO.Directory]::Exists($snapshotRoot)) {
    throw "快照目录不存在：$snapshotRoot"
}
Assert-SafePathChain -Path $snapshotRoot -Label '快照目录' -RequireExistingDirectory

if (Test-PathEntryExists -Path $destinationRoot) {
    throw "目标目录必须不存在，拒绝覆盖或复用已有路径：$destinationRoot"
}
Assert-SafePathChain -Path $destinationRoot -Label '目标目录'
$destinationParent = [IO.Path]::GetDirectoryName($destinationRoot)
if ([string]::IsNullOrEmpty($destinationParent) -or -not [IO.Directory]::Exists($destinationParent)) {
    throw "目标目录的上级目录必须存在：$destinationParent"
}
if (Test-PathSameOrWithin -ParentPath $snapshotRoot -ChildPath $destinationRoot) {
    throw '目标目录不能位于快照目录内部（禁止嵌套）。'
}
if (Test-PathSameOrWithin -ParentPath $destinationRoot -ChildPath $snapshotRoot) {
    throw '快照目录不能位于目标目录内部（禁止嵌套）。'
}

$manifestPath = $null
$dataRoot = $null
foreach ($child in @([IO.Directory]::EnumerateFileSystemEntries($snapshotRoot))) {
    $name = [IO.Path]::GetFileName($child)
    if ($name -cne 'manifest.json' -and $name -cne $script:DataDirectoryName) {
        throw "快照根目录包含不允许的条目：$name"
    }
    $attributes = [IO.File]::GetAttributes($child)
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "拒绝快照中的符号链接、目录联接或其他重解析点：$name"
    }
    if ($name -ceq 'manifest.json') {
        if (($attributes -band [IO.FileAttributes]::Directory) -ne 0) {
            throw '快照中的 manifest.json 不是普通文件。'
        }
        $manifestPath = $child
    } else {
        if (($attributes -band [IO.FileAttributes]::Directory) -eq 0) {
            throw '快照中的 data 不是目录。'
        }
        $dataRoot = $child
    }
}
if ($null -eq $manifestPath) { throw '快照缺少 manifest.json。' }
if ($null -eq $dataRoot) { throw '快照缺少 data 目录。' }

try {
    $manifestJson = [IO.File]::ReadAllText($manifestPath, [Text.UTF8Encoding]::new($false, $true))
} catch {
    throw "无法读取 manifest.json：$($_.Exception.Message)"
}
try {
    $manifest = $manifestJson | ConvertFrom-Json -ErrorAction Stop
} catch {
    throw "manifest.json 不是有效的 JSON：$($_.Exception.Message)"
}
if ($null -eq $manifest -or $manifest -isnot [System.Management.Automation.PSCustomObject]) {
    throw 'manifest.json 顶层必须是对象。'
}

$formatVersion = Get-NonNegativeInt64Property -Object $manifest -Name 'formatVersion' -Context 'manifest.'
if ($formatVersion -ne 1) { throw "不支持的清单格式版本：$formatVersion" }
$hashAlgorithm = Get-StringProperty -Object $manifest -Name 'hashAlgorithm' -Context 'manifest.'
if ($hashAlgorithm -cne 'SHA-256') { throw "不支持的哈希算法：$hashAlgorithm" }
$dataDirectoryValue = Get-StringProperty -Object $manifest -Name 'dataDirectory' -Context 'manifest.'
if ($dataDirectoryValue -cne $script:DataDirectoryName) { throw "清单 dataDirectory 无效：$dataDirectoryValue" }
$databasePath = "$($script:DataDirectoryName)/$($script:MainDatabaseName)"
$databaseValue = Get-StringProperty -Object $manifest -Name 'database' -Context 'manifest.'
if ($databaseValue -cne $databasePath) { throw "清单 database 无效：$databaseValue" }
$fileCount = Get-NonNegativeInt64Property -Object $manifest -Name 'fileCount' -Context 'manifest.'
$totalBytes = Get-NonNegativeInt64Property -Object $manifest -Name 'totalBytes' -Context 'manifest.'
$filesProperty = Get-RequiredProperty -Object $manifest -Name 'files' -Context 'manifest.'
$filesValue = $filesProperty.Value
if ($null -eq $filesValue -or $filesValue -isnot [System.Array]) {
    throw '清单 files 必须是数组。'
}
$manifestFiles = @($filesValue)
if ([long]$manifestFiles.Count -ne $fileCount) {
    throw "清单 fileCount 与 files 数量不一致：$fileCount ≠ $($manifestFiles.Count)"
}

$entries = [Collections.Generic.List[object]]::new()
$seenPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$sumBytes = [long]0
for ($index = 0; $index -lt $manifestFiles.Count; $index++) {
    $item = $manifestFiles[$index]
    $context = "files[$index]."
    if ($null -eq $item -or $item -isnot [System.Management.Automation.PSCustomObject]) {
        throw "清单 files[$index] 不是对象。"
    }
    $pathValue = Get-StringProperty -Object $item -Name 'path' -Context $context
    $path = Assert-ValidManifestPath -Path $pathValue -Context "清单 $($context)path"
    if (-not $seenPaths.Add($path)) {
        throw "清单包含重复路径：$path"
    }
    $size = Get-NonNegativeInt64Property -Object $item -Name 'size' -Context $context
    $hashValue = Get-StringProperty -Object $item -Name 'sha256' -Context $context
    $hash = $hashValue.ToLowerInvariant()
    if ($hash -cnotmatch '^[0-9a-f]{64}$') {
        throw "清单 $($context)sha256 格式无效：$hashValue"
    }
    if ($size -gt ([long]::MaxValue - $sumBytes)) {
        throw '清单总大小溢出。'
    }
    $sumBytes += $size
    $entries.Add([pscustomobject]@{
        Path = $path
        RelativePath = $path.Substring($script:DataDirectoryName.Length + 1).Replace('/', [IO.Path]::DirectorySeparatorChar)
        Size = [long]$size
        Sha256 = $hash
    })
}
if ($sumBytes -ne $totalBytes) {
    throw "清单 totalBytes 与文件大小之和不一致：$totalBytes ≠ $sumBytes"
}
if (-not $seenPaths.Contains($databasePath)) {
    throw "清单缺少主数据库：$databasePath"
}
foreach ($entry in $entries) {
    $parts = ([string]$entry.Path).Split([char]'/')
    for ($prefixLength = $parts.Count - 1; $prefixLength -ge 1; $prefixLength--) {
        $prefix = [string]::Join('/', $parts, 0, $prefixLength)
        if ($seenPaths.Contains($prefix)) {
            throw "清单路径冲突（文件与目录同名）：$prefix 与 $($entry.Path)"
        }
    }
}

$actualFiles = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
Add-SnapshotFiles -DataRoot $dataRoot -Files $actualFiles
if (-not $actualFiles.ContainsKey($databasePath)) {
    throw "快照缺少主数据库：$databasePath"
}
if ($actualFiles.Count -ne $entries.Count) {
    throw "快照文件数量与清单不一致：清单 $($entries.Count) 个，实际 $($actualFiles.Count) 个。"
}
foreach ($entry in $entries) {
    $manifestEntryPath = [string]$entry.Path
    if (-not $actualFiles.ContainsKey($manifestEntryPath)) {
        throw "快照缺少清单中的文件：$manifestEntryPath"
    }
}
foreach ($actualPath in $actualFiles.Keys) {
    if (-not $seenPaths.Contains($actualPath)) {
        throw "快照包含清单之外的文件：$actualPath"
    }
}

$timestamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmssZ', [Globalization.CultureInfo]::InvariantCulture)
$stagingPath = $null
for ($attempt = 0; $attempt -lt 16; $attempt++) {
    $suffix = [Guid]::NewGuid().ToString('N').Substring(0, 12)
    $candidate = [IO.Path]::Combine($destinationParent, ".AgentMail-Restore-$timestamp-$suffix.partial")
    if (-not (Test-PathEntryExists -Path $candidate)) {
        $stagingPath = $candidate
        break
    }
}
if ($null -eq $stagingPath) { throw '无法生成唯一的暂存目录名。' }

$stagingCreated = $false
$published = $false
try {
    [IO.Directory]::CreateDirectory($stagingPath) | Out-Null
    $stagingCreated = $true

    $copiedBytes = [long]0
    foreach ($entry in $entries) {
        $manifestEntryPath = [string]$entry.Path
        $sourcePath = [string]$actualFiles[$manifestEntryPath]
        $bytes = Copy-VerifiedFile -Entry $entry -SourcePath $sourcePath -DestinationRoot $stagingPath
        if ($bytes -gt ([long]::MaxValue - $copiedBytes)) {
            throw '恢复文件总大小溢出。'
        }
        $copiedBytes += $bytes
    }
    if ($copiedBytes -ne $totalBytes) {
        throw "恢复文件总大小与清单不一致：$copiedBytes ≠ $totalBytes"
    }

    $stagedDatabase = Join-WithinRoot -Root $stagingPath -RelativePath $script:MainDatabaseName
    if (-not [IO.File]::Exists($stagedDatabase)) {
        throw "暂存目录缺少主数据库：$($script:MainDatabaseName)"
    }

    if (Test-PathEntryExists -Path $destinationRoot) {
        throw "目标路径已存在，拒绝覆盖：$destinationRoot"
    }
    [IO.Directory]::Move($stagingPath, $destinationRoot)
    $published = $true
    $stagingCreated = $false
} catch {
    $restoreError = $_
    if ($stagingCreated -and -not $published) {
        try {
            Remove-OwnStaging -Path $stagingPath -ParentDirectory $destinationParent
        } catch {
            Write-Warning "清理本次暂存目录失败：$stagingPath（$($_.Exception.Message)）"
        }
    }
    throw $restoreError
}

Write-Host "恢复完成：$destinationRoot"
Write-Host "文件数：$($entries.Count)；总大小：$totalBytes 字节；SHA-256 校验通过。"
