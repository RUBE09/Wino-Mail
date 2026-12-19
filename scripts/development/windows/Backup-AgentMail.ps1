#requires -Version 7.2
<#
.SYNOPSIS
离线备份所选包配置（默认 AgentWork.AgentMail.Debug，或 AgentWork.AgentMail 本地旁加载包）的本地邮箱数据。

.DESCRIPTION
在应用完全退出时，把所选 Windows Agent Mail 包配置的本地邮箱数据复制为一个新的独立快照：
主数据库 Wino210.db、SQLite sidecar（-wal、-shm、-journal，存在时一并复制）、
Mime\ 目录、CalendarAttachments\ 目录，以及 LocalState 根目录中的可选文件
agent-automation-state.json（存在时一并复制；不存在时跳过）。每次备份在目标目录中创建唯一快照目录，
快照内的 manifest.json 记录相对路径、大小和 SHA-256，并在复制后逐个校验哈希。

-PackageProfile 默认是 Debug，对应 AgentWork.AgentMail.Debug 包的 LocalState，
即 %LOCALAPPDATA%\Packages\<PackageFamilyName>\LocalState。
显式传入 -PackageProfile AgentMailSideload 时只解析 AgentWork.AgentMail 本地旁加载包的 LocalState；
不会回退到另一个包配置，也不会混用两个包的数据目录。
可用 -SourceDirectory 覆盖自动源目录，指向显式目录（例如合成的测试目录）；该目录同样必须包含 Wino210.db。
提供 -SourceDirectory 时直接使用该目录作为源，不按 -PackageProfile 自动查找包 LocalState。

脚本不会复制凭据库：secure\、credentials\、OutlookCache.bin、WinoMailGmailTokenStore\、
PushRelay\ 和旧版 sync-snapshot\ 均不在备份范围内；LocalState 根目录中除
agent-automation-state.json 之外的其他 JSON 文件，以及日志、缩略图、搜索索引、智能分析数据库、
AI 模型、Windows LocalSettings 等非邮箱文件也不在范围内。
复制前后会重新扫描源目录并比较文件集合及元数据；备份期间源目录被新增、删除或修改时会中止且不生成快照。
脚本拒绝符号链接、目录联接和其他重解析点，拒绝源目录与目标目录相同或互相嵌套，
从不覆盖目标目录中已有的文件，也不删除源目录或目标目录中已有的文件。
失败时只会清理本次运行创建的 .AgentMail-Backup-*.partial 临时暂存目录。

.PARAMETER PackageProfile
可选。要解析的包配置：Debug（默认，对应 AgentWork.AgentMail.Debug）或
AgentMailSideload（对应 AgentWork.AgentMail 本地旁加载包）。
每个配置只查找自身对应的包，不会跨配置回退或混用。
提供 -SourceDirectory 时源目录优先，不按此参数自动解析 LocalState。

.PARAMETER SourceDirectory
可选的源目录。省略时按 -PackageProfile 自动解析对应包的 LocalState。
提供该参数时用于覆盖默认包 LocalState、合成测试目录或手工指定的 LocalState；目录必须存在且包含 Wino210.db。

.PARAMETER DestinationDirectory
必填的备份根目录。脚本会在其中创建新快照，不覆盖已有快照或文件。
目录不存在时会创建（不会删除已有内容）。

.EXAMPLE
pwsh -NoProfile -File .\scripts\development\windows\Backup-AgentMail.ps1 -DestinationDirectory D:\Backups\AgentMail

备份当前用户默认 Debug 配置的 AgentWork.AgentMail.Debug 包 LocalState。

.EXAMPLE
pwsh -NoProfile -File .\scripts\development\windows\Backup-AgentMail.ps1 -PackageProfile AgentMailSideload -DestinationDirectory D:\Backups\AgentMail

备份当前用户本地旁加载的 AgentWork.AgentMail 包 LocalState。

.EXAMPLE
pwsh -NoProfile -File .\scripts\development\windows\Backup-AgentMail.ps1 -SourceDirectory C:\temp\agentmail-synthetic-source -DestinationDirectory C:\temp\agentmail-backup

使用显式合成源目录覆盖默认源，测试离线备份流程。

.NOTES
还原限制
- 本脚本只生成备份快照，不提供自动还原命令，也不会修改源目录。
- 还原或复制回 LocalState 前必须先完全退出应用（包括托盘和后台进程），否则 SQLite 数据库可能损坏。
- 快照中的 data\ 目录按 LocalState 的相对布局保存文件。还原时需把 data\ 下的内容放回 LocalState；
  还原前应先对当前 LocalState 另行备份。
- Wino210.db 必须与同一次快照中的 -wal、-shm、-journal 成组使用。不要把备份中的数据库与旧的、
  其他时间点的 sidecar 混在一起，否则可能导致数据库损坏或数据丢失。
- 备份不含账号密码、OAuth/Google 令牌、推送凭据等凭据库文件，恢复后通常需要重新登录或验证账号；
  DPAPI 保护的内容即使被复制，也无法在另一个 Windows 用户或另一台电脑上解密。
- 备份只代表应用关闭时的本地状态，不包含之后的新邮件、草稿或服务器端变化，也不能替代服务端邮箱备份。
- 数据库结构会随应用版本升级；脚本不保证旧版本或未来版本之间可直接兼容。应用启动时可能迁移数据库，
  建议保留原始快照并用相同或更新的应用版本恢复。
- Windows LocalSettings、日志、缩略图缓存、搜索索引、智能分析数据库、AI 模型、自定义主题等未包含在快照中，
  恢复后由应用重建或重新配置。

隐私
- 快照是未加密、未压缩的原始文件副本。Wino210.db 可能包含邮件元数据、主题、正文片段、联系人、日历、
  待办、账户地址等信息；Mime\ 和 CalendarAttachments\ 可能包含完整邮件、附件和日历附件。
  agent-automation-state.json 同样是原样复制的明文 JSON，可能包含已保存自动规则的筛选关键词、发件人、
  分类、待办与已完成邮件的主题和账户等元数据，以及规则的自动运行标志（AutoRun）。该标志为真时，
  应用可能自动对匹配的收件箱邮件执行规则并生成待办；恢复旧快照后请检查并确认该自动运行标志。
  manifest.json 只记录相对文件名、大小和 SHA-256，不记录绝对源路径或凭据内容，但仍会暴露文件数量和名称。
- 快照不会包含凭据库文件，但 Wino210.db 是原样复制的，旧版本尚未完成迁移的安装仍可能在数据库列中
  残留明文凭据；因此整个快照都必须按敏感数据保管。
- 请将目标目录放在受 Windows 账户权限和 BitLocker 等机制保护的本地磁盘，限制访问权限，
  不要上传到共享位置或公开网络存储；不再需要的快照应安全销毁。
- 脚本不会读取或复制凭据库文件（包括 secure\ 目录），也不会把邮件内容或 agent-automation-state.json
  的内容输出到控制台。
#>
[CmdletBinding()]
param(
    [Parameter()]
    [Alias('Source', 'SourceDir', 'SourcePath')]
    [string]$SourceDirectory,

    [Parameter(Mandatory = $true)]
    [Alias('Destination', 'DestinationDir', 'DestinationPath', 'Dest')]
    [ValidateNotNullOrEmpty()]
    [string]$DestinationDirectory,

    [Parameter()]
    [Alias('Profile')]
    [ValidateSet('Debug', 'AgentMailSideload')]
    [string]$PackageProfile = 'Debug'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:PackageProfiles = @{
    'Debug' = [pscustomobject]@{
        Name = 'Debug'
        PackageName = 'AgentWork.AgentMail.Debug'
    }
    'AgentMailSideload' = [pscustomobject]@{
        Name = 'AgentMailSideload'
        PackageName = 'AgentWork.AgentMail'
    }
}
$script:MainDatabaseName = 'Wino210.db'
$script:AutomationStateFileName = 'agent-automation-state.json'
$script:SidecarSuffixes = @('-wal', '-shm', '-journal')
$script:DataDirectories = @('Mime', 'CalendarAttachments')
$script:AppProcessNames = @('Wino.Mail.WinUI', 'Wino.NotificationHost', 'Wino.WidgetHost')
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

function Get-PackageInfo {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][string]$PackageName)

    if (-not $IsWindows) { return $null }
    if ($null -eq (Get-Command -Name 'Get-AppxPackage' -ErrorAction SilentlyContinue)) { return $null }

    try {
        $packages = @(Get-AppxPackage -Name $PackageName -ErrorAction SilentlyContinue | Where-Object { [string]::Equals([string]$_.Name, $PackageName, [StringComparison]::OrdinalIgnoreCase) })
    } catch {
        return $null
    }
    if ($packages.Count -eq 0) { return $null }

    $families = [Collections.Generic.List[string]]::new()
    $locations = [Collections.Generic.List[string]]::new()
    foreach ($package in $packages) {
        $family = [string]$package.PackageFamilyName
        if (-not [string]::IsNullOrWhiteSpace($family) -and -not $families.Contains($family)) {
            $families.Add($family)
        }

        $location = [string]$package.InstallLocation
        if (-not [string]::IsNullOrWhiteSpace($location)) {
            try {
                $normalized = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($location))
                if (-not $locations.Contains($normalized)) { $locations.Add($normalized) }
            } catch { }
        }
    }

    if ($families.Count -eq 0) { return $null }
    return [pscustomobject]@{
        Name = $PackageName
        FamilyNames = [string[]]$families.ToArray()
        InstallLocations = [string[]]$locations.ToArray()
    }
}

function Get-AppRunningProcesses {
    [CmdletBinding()]
    param([AllowNull()][object]$PackageInfo)

    $result = [Collections.Generic.List[object]]::new()
    $seen = [Collections.Generic.HashSet[int]]::new()
    foreach ($process in @(Get-Process -ErrorAction SilentlyContinue)) {
        $processPath = $null
        try { $processPath = $process.Path } catch { $processPath = $null }

        $isMatch = $false
        if (-not [string]::IsNullOrWhiteSpace($processPath) -and $null -ne $PackageInfo) {
            $normalizedPath = $processPath
            try { $normalizedPath = [IO.Path]::GetFullPath($processPath) } catch { }
            foreach ($location in @($PackageInfo.InstallLocations)) {
                if ([string]::IsNullOrWhiteSpace([string]$location)) { continue }
                $prefix = ([string]$location).TrimEnd('\', '/') + [string][IO.Path]::DirectorySeparatorChar
                if ($normalizedPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                    $isMatch = $true
                    break
                }
            }
        }

        if (-not $isMatch) {
            foreach ($name in $script:AppProcessNames) {
                if ([string]::Equals([string]$process.ProcessName, $name, [StringComparison]::OrdinalIgnoreCase)) {
                    $isMatch = $true
                    break
                }
            }
        }

        if ($isMatch -and $seen.Add([int]$process.Id)) {
            $result.Add([pscustomobject]@{
                Id = [int]$process.Id
                ProcessName = [string]$process.ProcessName
                Path = $processPath
            })
        }
    }

    return $result.ToArray()
}

function Assert-AppClosed {
    [CmdletBinding()]
    param([AllowNull()][object]$PackageInfo)

    $running = @(Get-AppRunningProcesses -PackageInfo $PackageInfo)
    if ($running.Count -gt 0) {
        $list = ($running | ForEach-Object { "$($_.ProcessName) (PID $($_.Id))" }) -join '、'
        throw "应用仍在运行，请先完全退出应用（包括托盘和后台进程）后再备份：$list"
    }
}

function Add-FileEntry {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][Collections.Generic.List[object]]$Entries,
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][IO.FileInfo]$FileInfo,
        [Parameter()][AllowEmptyString()][string]$RelativePathOverride
    )

    if ($PSBoundParameters.ContainsKey('RelativePathOverride') -and -not [string]::IsNullOrEmpty($RelativePathOverride)) {
        $relativePath = $RelativePathOverride
    } else {
        $relativePath = [IO.Path]::GetRelativePath($Root, $FileInfo.FullName)
    }
    if ([string]::IsNullOrEmpty($relativePath) -or
        [IO.Path]::IsPathRooted($relativePath) -or
        $relativePath -eq '..' -or
        $relativePath.StartsWith('..' + [IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal)) {
        throw "无法计算源文件的相对路径：$($FileInfo.FullName)"
    }

    $separators = [char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    $segments = $relativePath.Split($separators, [StringSplitOptions]::None)
    $invalidChars = [IO.Path]::GetInvalidFileNameChars()
    foreach ($segment in $segments) {
        if ([string]::IsNullOrEmpty($segment) -or $segment -eq '.' -or $segment -eq '..') {
            throw "源文件相对路径包含空路径段或遍历段：$relativePath"
        }
        if ($segment.EndsWith('.') -or $segment.EndsWith(' ')) {
            throw "源文件相对路径包含无效路径段：$relativePath"
        }
        if ($segment -match '^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9\u00b9\u00b2\u00b3]|LPT[1-9\u00b9\u00b2\u00b3])(\..*)?$') {
            throw "源文件相对路径包含 Windows 保留名称：$relativePath"
        }
        foreach ($invalid in $invalidChars) {
            if ($segment.IndexOf($invalid) -ge 0) {
                throw "源文件相对路径包含非法字符：$relativePath"
            }
        }
    }

    $Entries.Add([pscustomobject]@{
        RelativePath = $relativePath
        FullPath = $FileInfo.FullName
        Size = [long]$FileInfo.Length
        LastWriteUtcTicks = [long]$FileInfo.LastWriteTimeUtc.Ticks
        CreationUtcTicks = [long]$FileInfo.CreationTimeUtc.Ticks
    })
}

function Add-DirectoryFiles {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$DirectoryPath,
        [Parameter()][AllowEmptyString()][string]$CanonicalRootName,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][Collections.Generic.List[object]]$Entries
    )

    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($DirectoryPath)
    while ($pending.Count -gt 0) {
        $current = $pending.Pop()
        $currentAttributes = [IO.File]::GetAttributes($current)
        if (($currentAttributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            $relativeCurrent = [IO.Path]::GetRelativePath($Root, $current)
            throw "拒绝备份符号链接、目录联接或其他重解析点目录：$relativeCurrent"
        }
        foreach ($child in @([IO.Directory]::EnumerateFileSystemEntries($current))) {
            $attributes = [IO.File]::GetAttributes($child)
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                $relative = [IO.Path]::GetRelativePath($Root, $child)
                throw "拒绝备份符号链接、目录联接或其他重解析点：$relative"
            }

            if (($attributes -band [IO.FileAttributes]::Directory) -ne 0) {
                $pending.Push($child)
            } else {
                if (-not [string]::IsNullOrEmpty($CanonicalRootName)) {
                    $leafRelative = [IO.Path]::GetRelativePath($DirectoryPath, $child)
                    $relativeOverride = [IO.Path]::Combine($CanonicalRootName, $leafRelative)
                    Add-FileEntry -Entries $Entries -Root $Root -FileInfo ([IO.FileInfo]::new($child)) -RelativePathOverride $relativeOverride
                } else {
                    Add-FileEntry -Entries $Entries -Root $Root -FileInfo ([IO.FileInfo]::new($child))
                }
            }
        }
    }
}

function Get-SourceEntries {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][string]$SourceRoot)

    if (-not [IO.Directory]::Exists($SourceRoot)) {
        throw "源目录不存在：$SourceRoot"
    }
    $rootAttributes = [IO.File]::GetAttributes($SourceRoot)
    if (($rootAttributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "源目录不能是符号链接、目录联接或其他重解析点：$SourceRoot"
    }

    $rootEntries = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($child in [IO.Directory]::EnumerateFileSystemEntries($SourceRoot)) {
        $name = [IO.Path]::GetFileName($child)
        if ($rootEntries.ContainsKey($name)) {
            throw "源目录中存在仅大小写不同的重复条目：$name"
        }
        $rootEntries.Add($name, $child)
    }

    if (-not $rootEntries.ContainsKey($script:MainDatabaseName)) {
        throw "找不到主数据库 $($script:MainDatabaseName)：$SourceRoot"
    }

    $entries = [Collections.Generic.List[object]]::new()

    $databasePath = $rootEntries[$script:MainDatabaseName]
    $databaseAttributes = [IO.File]::GetAttributes($databasePath)
    if (($databaseAttributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "拒绝使用符号链接、目录联接或其他重解析点作为主数据库：$($script:MainDatabaseName)"
    }
    if (($databaseAttributes -band [IO.FileAttributes]::Directory) -ne 0) {
        throw "主数据库路径不是普通文件：$databasePath"
    }
    Add-FileEntry -Entries $entries -Root $SourceRoot -FileInfo ([IO.FileInfo]::new($databasePath)) -RelativePathOverride $script:MainDatabaseName

    foreach ($suffix in $script:SidecarSuffixes) {
        $sidecarName = $script:MainDatabaseName + $suffix
        if (-not $rootEntries.ContainsKey($sidecarName)) { continue }

        $sidecarPath = $rootEntries[$sidecarName]
        $sidecarAttributes = [IO.File]::GetAttributes($sidecarPath)
        if (($sidecarAttributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "拒绝使用符号链接、目录联接或其他重解析点作为 SQLite sidecar：$sidecarName"
        }
        if (($sidecarAttributes -band [IO.FileAttributes]::Directory) -ne 0) {
            throw "SQLite sidecar 路径不是普通文件：$sidecarPath"
        }
        Add-FileEntry -Entries $entries -Root $SourceRoot -FileInfo ([IO.FileInfo]::new($sidecarPath)) -RelativePathOverride $sidecarName
    }

    if ($rootEntries.ContainsKey($script:AutomationStateFileName)) {
        $automationStatePath = $rootEntries[$script:AutomationStateFileName]
        $automationStateAttributes = [IO.File]::GetAttributes($automationStatePath)
        if (($automationStateAttributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "拒绝使用符号链接、目录联接或其他重解析点作为代理自动化状态文件：$($script:AutomationStateFileName)"
        }
        if (($automationStateAttributes -band [IO.FileAttributes]::Directory) -ne 0) {
            throw "代理自动化状态文件路径不是普通文件：$automationStatePath"
        }
        Add-FileEntry -Entries $entries -Root $SourceRoot -FileInfo ([IO.FileInfo]::new($automationStatePath)) -RelativePathOverride $script:AutomationStateFileName
    }

    foreach ($directoryName in $script:DataDirectories) {
        if (-not $rootEntries.ContainsKey($directoryName)) { continue }

        $directoryPath = $rootEntries[$directoryName]
        $directoryAttributes = [IO.File]::GetAttributes($directoryPath)
        if (($directoryAttributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "拒绝备份符号链接、目录联接或其他重解析点目录：$directoryName"
        }
        if (($directoryAttributes -band [IO.FileAttributes]::Directory) -eq 0) {
            throw "预期为目录，但实际是文件：$directoryPath"
        }
        Add-DirectoryFiles -Root $SourceRoot -DirectoryPath $directoryPath -CanonicalRootName $directoryName -Entries $entries
    }

    return @($entries | Sort-Object -Property RelativePath)
}

function Get-SourceFingerprint {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][object[]]$Entries)

    $parts = [Collections.Generic.List[string]]::new()
    foreach ($entry in $Entries) {
        $parts.Add("$($entry.RelativePath)|$($entry.Size)|$($entry.LastWriteUtcTicks)|$($entry.CreationUtcTicks)")
    }
    return ($parts -join "`n")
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

function Copy-FileAndVerify {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][object]$Entry,
        [Parameter(Mandatory = $true)][string]$DestinationRoot
    )

    $destinationRootFull = [IO.Path]::GetFullPath($DestinationRoot)
    $destinationFull = [IO.Path]::GetFullPath([IO.Path]::Combine($destinationRootFull, [string]$Entry.RelativePath))
    if (-not (Test-PathSameOrWithin -ParentPath $destinationRootFull -ChildPath $destinationFull) -or
        [string]::Equals($destinationRootFull, $destinationFull, [StringComparison]::OrdinalIgnoreCase)) {
        throw "目标文件路径越出快照数据目录：$($Entry.RelativePath)"
    }

    $destinationDirectory = [IO.Path]::GetDirectoryName($destinationFull)
    if (-not [IO.Directory]::Exists($destinationDirectory)) {
        [IO.Directory]::CreateDirectory($destinationDirectory) | Out-Null
    }

    $before = [IO.FileInfo]::new([string]$Entry.FullPath)
    if (-not $before.Exists) {
        throw "源文件在备份期间消失：$($Entry.RelativePath)"
    }
    if (($before.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "源文件在备份期间变为符号链接或重解析点：$($Entry.RelativePath)"
    }
    if ([long]$before.Length -ne [long]$Entry.Size -or
        [long]$before.LastWriteTimeUtc.Ticks -ne [long]$Entry.LastWriteUtcTicks -or
        [long]$before.CreationTimeUtc.Ticks -ne [long]$Entry.CreationUtcTicks) {
        throw "源文件在备份期间发生变化：$($Entry.RelativePath)"
    }

    $bytesCopied = [long]0
    $hash = $null
    $incremental = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
    try {
        $sourceStream = [IO.FileStream]::new(
            [string]$Entry.FullPath,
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
        throw "读取源文件时长度不一致（源可能已变化）：$($Entry.RelativePath)"
    }

    $after = [IO.FileInfo]::new([string]$Entry.FullPath)
    if (-not $after.Exists -or
        ($after.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
        [long]$after.Length -ne [long]$Entry.Size -or
        [long]$after.LastWriteTimeUtc.Ticks -ne [long]$Entry.LastWriteUtcTicks -or
        [long]$after.CreationTimeUtc.Ticks -ne [long]$Entry.CreationUtcTicks) {
        throw "源文件在复制期间发生变化：$($Entry.RelativePath)"
    }

    $destinationInfo = [IO.FileInfo]::new($destinationFull)
    if (-not $destinationInfo.Exists -or [long]$destinationInfo.Length -ne [long]$Entry.Size) {
        throw "副本大小校验失败：$($Entry.RelativePath)"
    }
    $destinationHash = Get-FileSha256 -Path $destinationFull
    if ($destinationHash -cne $hash) {
        throw "副本 SHA-256 校验失败：$($Entry.RelativePath)"
    }

    return [pscustomobject]@{
        RelativePath = [string]$Entry.RelativePath
        Size = [long]$Entry.Size
        Sha256 = [string]$hash
    }
}

function Write-ManifestFile {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][Collections.IDictionary]$Content
    )

    $json = $Content | ConvertTo-Json -Depth 8
    $encoding = [Text.UTF8Encoding]::new($false)
    $bytes = $encoding.GetBytes($json + [Environment]::NewLine)
    $stream = [IO.FileStream]::new($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Flush($true)
    } finally {
        $stream.Dispose()
    }
}

function Remove-OwnStaging {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$DestinationRoot
    )

    $fullPath = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    $destinationFull = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($DestinationRoot))
    if (-not (Test-PathSameOrWithin -ParentPath $destinationFull -ChildPath $fullPath) -or
        [string]::Equals($fullPath, $destinationFull, [StringComparison]::OrdinalIgnoreCase)) {
        throw "拒绝清理目标目录之外的路径：$fullPath"
    }

    $leafName = [IO.Path]::GetFileName($fullPath)
    if (-not $leafName.StartsWith('.AgentMail-Backup-', [StringComparison]::Ordinal) -or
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
if ([string]::IsNullOrWhiteSpace($DestinationDirectory)) {
    throw '必须指定 -DestinationDirectory。'
}

$basePath = (Get-Location).ProviderPath
$destinationRoot = Resolve-FullPath -Path $DestinationDirectory -BasePath $basePath
$selectedProfile = $script:PackageProfiles[$PackageProfile]
$selectedProfileName = [string]$selectedProfile.Name
$selectedPackageName = [string]$selectedProfile.PackageName
$sourceWasSpecified = $PSBoundParameters.ContainsKey('SourceDirectory') -or
    $PSBoundParameters.ContainsKey('Source') -or
    $PSBoundParameters.ContainsKey('SourceDir') -or
    $PSBoundParameters.ContainsKey('SourcePath')
$packageInfo = Get-PackageInfo -PackageName $selectedPackageName

if ($sourceWasSpecified) {
    if ([string]::IsNullOrWhiteSpace($SourceDirectory)) {
        throw '-SourceDirectory 不能为空。'
    }
    $sourceRoot = Resolve-FullPath -Path $SourceDirectory -BasePath $basePath
    $sourceKind = 'explicit-directory'
} else {
    if ($null -eq $packageInfo -or @($packageInfo.FamilyNames).Count -eq 0) {
        throw "未找到当前用户为配置 $selectedProfileName 安装的包 $selectedPackageName。请确认该包已为当前用户安装，或使用 -SourceDirectory 指定 LocalState 目录。"
    }
    if (@($packageInfo.FamilyNames).Count -ne 1) {
        throw "当前用户存在多个 $selectedPackageName 包系列，无法确定配置 $selectedProfileName 的默认 LocalState：$($packageInfo.FamilyNames -join '、')。请使用 -SourceDirectory 明确指定。"
    }
    if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        throw '环境变量 LOCALAPPDATA 为空，无法确定包的 LocalState 路径。'
    }

    $localStatePath = [IO.Path]::Combine($env:LOCALAPPDATA, 'Packages', [string]$packageInfo.FamilyNames[0], 'LocalState')
    $sourceRoot = Resolve-FullPath -Path $localStatePath -BasePath $basePath
    $sourceKind = 'package-localstate'
}

if (-not [IO.Directory]::Exists($sourceRoot)) {
    throw "源目录不存在：$sourceRoot"
}
Assert-SafePathChain -Path $sourceRoot -Label '源目录' -RequireExistingDirectory
Assert-SafePathChain -Path $destinationRoot -Label '目标目录'

if (Test-PathSameOrWithin -ParentPath $sourceRoot -ChildPath $destinationRoot) {
    throw '目标目录不能是源目录本身，也不能位于源目录内部（禁止嵌套）。'
}
if (Test-PathSameOrWithin -ParentPath $destinationRoot -ChildPath $sourceRoot) {
    throw '源目录不能位于目标目录内部（禁止嵌套）。'
}

Assert-AppClosed -PackageInfo $packageInfo

$preEntries = @(Get-SourceEntries -SourceRoot $sourceRoot)
$preFingerprint = Get-SourceFingerprint -Entries $preEntries

if (-not [IO.Directory]::Exists($destinationRoot)) {
    [IO.Directory]::CreateDirectory($destinationRoot) | Out-Null
    Assert-SafePathChain -Path $destinationRoot -Label '目标目录' -RequireExistingDirectory
}
if ([IO.File]::Exists($destinationRoot)) {
    throw "目标路径不是目录：$destinationRoot"
}
if (-not [IO.Directory]::Exists($destinationRoot)) {
    throw "目标目录不存在且创建失败：$destinationRoot"
}

Assert-AppClosed -PackageInfo $packageInfo

$timestamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmssZ', [Globalization.CultureInfo]::InvariantCulture)
$finalPath = $null
$stagingPath = $null
for ($attempt = 0; $attempt -lt 16; $attempt++) {
    $suffix = [Guid]::NewGuid().ToString('N').Substring(0, 12)
    $candidateFinal = [IO.Path]::Combine($destinationRoot, "AgentMail-Backup-$timestamp-$suffix")
    $candidateStaging = [IO.Path]::Combine($destinationRoot, ".AgentMail-Backup-$timestamp-$suffix.partial")
    if (-not [IO.Directory]::Exists($candidateFinal) -and
        -not [IO.File]::Exists($candidateFinal) -and
        -not [IO.Directory]::Exists($candidateStaging) -and
        -not [IO.File]::Exists($candidateStaging)) {
        $finalPath = $candidateFinal
        $stagingPath = $candidateStaging
        break
    }
}
if ($null -eq $stagingPath) {
    throw '无法生成唯一快照目录名。'
}

$stagingCreated = $false
$published = $false
try {
    [IO.Directory]::CreateDirectory($stagingPath) | Out-Null
    $stagingCreated = $true
    $stagingData = [IO.Path]::Combine($stagingPath, 'data')
    [IO.Directory]::CreateDirectory($stagingData) | Out-Null

    $records = [Collections.Generic.List[object]]::new()
    $totalBytes = [long]0
    foreach ($entry in $preEntries) {
        $record = Copy-FileAndVerify -Entry $entry -DestinationRoot $stagingData
        $records.Add($record)
        $totalBytes += [long]$record.Size
    }

    Assert-AppClosed -PackageInfo $packageInfo
    $postEntries = @(Get-SourceEntries -SourceRoot $sourceRoot)
    $postFingerprint = Get-SourceFingerprint -Entries $postEntries
    if ($preFingerprint -cne $postFingerprint) {
        throw '源目录在备份期间发生变化（文件被新增、删除或修改），已中止且未生成快照。'
    }
    Assert-AppClosed -PackageInfo $packageInfo

    $manifestFiles = [Collections.Generic.List[object]]::new()
    foreach ($record in $records) {
        $relative = ([string]$record.RelativePath).Replace('\', '/')
        $manifestFiles.Add([ordered]@{
            path = "data/$relative"
            size = [long]$record.Size
            sha256 = [string]$record.Sha256
        })
    }
    $manifest = [ordered]@{
        formatVersion = 1
        createdAtUtc = [DateTime]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        hashAlgorithm = 'SHA-256'
        sourceKind = $sourceKind
        dataDirectory = 'data'
        database = 'data/Wino210.db'
        fileCount = [int]$manifestFiles.Count
        totalBytes = [long]$totalBytes
        files = [object[]]$manifestFiles.ToArray()
    }
    if ($sourceKind -eq 'package-localstate') {
        $manifest['packageName'] = $selectedPackageName
    }
    $manifestPath = [IO.Path]::Combine($stagingPath, 'manifest.json')
    Write-ManifestFile -Path $manifestPath -Content $manifest

    if ([IO.Directory]::Exists($finalPath) -or [IO.File]::Exists($finalPath)) {
        throw "快照目录已存在，拒绝覆盖：$finalPath"
    }
    [IO.Directory]::Move($stagingPath, $finalPath)
    $published = $true
    $stagingCreated = $false

    Write-Host "备份完成：$finalPath"
    Write-Host "清单：$(Join-Path $finalPath 'manifest.json')"
    Write-Host "文件数：$($records.Count)；总大小：$totalBytes 字节；SHA-256 校验通过。"
} catch {
    $backupError = $_
    if ($stagingCreated -and -not $published) {
        try {
            Remove-OwnStaging -Path $stagingPath -DestinationRoot $destinationRoot
        } catch {
            Write-Warning "清理本次临时目录失败：$stagingPath（$($_.Exception.Message)）"
        }
    }
    throw $backupError
}