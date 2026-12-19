#requires -Version 7.0
$ErrorActionPreference = 'Stop'

function Get-AgentMailProfileValue {
    param([object]$Object, [string]$Name)
    if ($null -eq $Object) { return $null }
    if ($Object -is [Collections.IDictionary]) {
        if ($Object.Contains($Name)) { return $Object[$Name] }
        return $null
    }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

function Get-AgentMailProfileMapValue {
    param([object]$Map, [string]$Name)
    if ($null -eq $Map) { return $null }
    if ($Map -is [Collections.IDictionary]) {
        foreach ($key in $Map.Keys) {
            if ([string]::Equals([string]$key, $Name, [StringComparison]::OrdinalIgnoreCase)) { return $Map[$key] }
        }
        return $null
    }
    foreach ($entry in $Map.PSObject.Properties) {
        if ([string]::Equals($entry.Name, $Name, [StringComparison]::OrdinalIgnoreCase)) { return $entry.Value }
    }
    return $null
}

function Get-AgentMailProfileMapEntries {
    param([object]$Map)
    if ($null -eq $Map) { return @() }
    if ($Map -is [Collections.IDictionary]) {
        $entries = foreach ($key in $Map.Keys) {
            [pscustomobject]@{ Name = [string]$key; Value = [string]$Map[$key] }
        }
        return @($entries)
    }
    $entries = foreach ($entry in $Map.PSObject.Properties) {
        if ($entry.MemberType -in @('NoteProperty', 'Property')) {
            [pscustomobject]@{ Name = [string]$entry.Name; Value = [string]$entry.Value }
        }
    }
    return @($entries)
}

function Read-AgentMailProfileFile {
    param(
        [Parameter(Mandatory)][string]$ProfilePath,
        [Parameter(Mandatory)][string]$Description
    )
    if (-not (Test-Path -LiteralPath $ProfilePath -PathType Leaf)) {
        throw "$Description not found: $ProfilePath"
    }
    try {
        $profile = Get-Content -LiteralPath $ProfilePath -Raw -Encoding utf8 | ConvertFrom-Json
    } catch {
        throw "$Description is not valid JSON: $ProfilePath ($($_.Exception.Message))"
    }
    if ($null -eq $profile) {
        throw "$Description is empty: $ProfilePath"
    }
    return $profile
}

function Test-AgentMailProfileValueEqual {
    param($Expected, $Actual)
    if ($null -eq $Expected -or $null -eq $Actual) {
        return ($null -eq $Expected -and $null -eq $Actual)
    }
    if ($Expected -is [string] -or $Actual -is [string]) {
        return [string]::Equals([string]$Expected, [string]$Actual, [StringComparison]::Ordinal)
    }
    if ($Expected -is [Collections.IDictionary] -or $Actual -is [Collections.IDictionary]) {
        if (-not ($Expected -is [Collections.IDictionary] -and $Actual -is [Collections.IDictionary])) { return $false }
        if ($Expected.Count -ne $Actual.Count) { return $false }
        foreach ($key in $Expected.Keys) {
            if (-not $Actual.Contains($key)) { return $false }
            if (-not (Test-AgentMailProfileValueEqual -Expected $Expected[$key] -Actual $Actual[$key])) { return $false }
        }
        return $true
    }
    if ($Expected -is [Collections.IEnumerable] -and $Actual -is [Collections.IEnumerable]) {
        $expectedItems = @($Expected)
        $actualItems = @($Actual)
        if ($expectedItems.Count -ne $actualItems.Count) { return $false }
        for ($index = 0; $index -lt $expectedItems.Count; $index++) {
            if (-not (Test-AgentMailProfileValueEqual -Expected $expectedItems[$index] -Actual $actualItems[$index])) { return $false }
        }
        return $true
    }
    if ($Expected -is [ValueType] -or $Actual -is [ValueType]) {
        return $Expected -eq $Actual
    }
    $expectedProperties = @($Expected.PSObject.Properties | Where-Object { $_.MemberType -in @('NoteProperty', 'Property') })
    $actualProperties = @($Actual.PSObject.Properties | Where-Object { $_.MemberType -in @('NoteProperty', 'Property') })
    if ($expectedProperties.Count -ne $actualProperties.Count) { return $false }
    foreach ($property in $expectedProperties) {
        $actualProperty = $actualProperties | Where-Object { $_.Name -ceq $property.Name } | Select-Object -First 1
        if ($null -eq $actualProperty) { return $false }
        if (-not (Test-AgentMailProfileValueEqual -Expected $property.Value -Actual $actualProperty.Value)) { return $false }
    }
    return $true
}

function Get-AgentMailDebugIdentity([string]$ProfilePath) {
    $profile = Read-AgentMailProfileFile -ProfilePath $ProfilePath -Description 'Debug release profile'
    $name = [string](Get-AgentMailProfileValue $profile 'PackageName')
    $publisher = [string](Get-AgentMailProfileValue $profile 'Publisher')
    if ([string]::IsNullOrWhiteSpace($name) -or [string]::IsNullOrWhiteSpace($publisher)) {
        throw "Debug release profile $ProfilePath must define PackageName and Publisher."
    }
    [pscustomobject]@{ Name = $name; Publisher = $publisher }
}

function Assert-AgentMailReleaseProfile {
    param(
        [Parameter(Mandatory)][string]$ProfilePath,
        [Parameter(Mandatory)][string]$SourceProfilePath,
        [Parameter(Mandatory)][string]$ExpectedName,
        [Parameter(Mandatory)][string]$ExpectedPublisher
    )
    $source = Read-AgentMailProfileFile -ProfilePath $SourceProfilePath -Description 'Debug release profile'
    $actual = Read-AgentMailProfileFile -ProfilePath $ProfilePath -Description 'Deployable release profile'
    $name = [string](Get-AgentMailProfileValue $actual 'PackageName')
    $publisher = [string](Get-AgentMailProfileValue $actual 'Publisher')
    if ($name -ne $ExpectedName) {
        throw "Unexpected package name '$name' in release profile $ProfilePath (expected '$ExpectedName')."
    }
    if ($publisher -ne $ExpectedPublisher) {
        throw "Unexpected package publisher '$publisher' in release profile $ProfilePath (expected '$ExpectedPublisher')."
    }
    if (-not (Test-AgentMailProfileValueEqual -Expected $source -Actual $actual)) {
        throw "Release profile $ProfilePath does not match $SourceProfilePath. Rebuild or remove stale output before launching."
    }
}

function Get-AgentMailManifestNode {
    param(
        [Parameter(Mandatory)][System.Xml.XmlNode]$Parent,
        [Parameter(Mandatory)][string]$XPath,
        [Parameter(Mandatory)][string]$ManifestPath,
        [Parameter(Mandatory)][string]$Description
    )
    $node = $Parent.SelectSingleNode($XPath)
    if ($null -eq $node) {
        throw "Deployable AppX manifest $ManifestPath is missing $Description."
    }
    [pscustomobject]@{ Node = $node }
}

function Assert-AgentMailManifestProfileFields {
    param(
        [Parameter(Mandatory)][xml]$Manifest,
        [Parameter(Mandatory)][string]$ManifestPath,
        [Parameter(Mandatory)][object]$Profile
    )
    $package = $Manifest.DocumentElement
    $displayNames = Get-AgentMailProfileValue $Profile 'DisplayNames'
    $publisherDisplayName = [string](Get-AgentMailProfileValue $Profile 'PublisherDisplayName')
    if ($null -ne $displayNames -or -not [string]::IsNullOrWhiteSpace($publisherDisplayName)) {
        $properties = (Get-AgentMailManifestNode -Parent $package -XPath "*[local-name()='Properties']" -ManifestPath $ManifestPath -Description 'Properties').Node
        if ($null -ne $displayNames) {
            $mailDisplayName = [string](Get-AgentMailProfileValue $displayNames 'Mail')
            if (-not [string]::IsNullOrWhiteSpace($mailDisplayName)) {
                $displayNode = (Get-AgentMailManifestNode -Parent $properties -XPath "*[local-name()='DisplayName']" -ManifestPath $ManifestPath -Description 'Properties/DisplayName').Node
                if ([string]$displayNode.InnerText -ne $mailDisplayName) {
                    throw "Unexpected display name '$([string]$displayNode.InnerText)' in $ManifestPath (expected '$mailDisplayName')."
                }
            }
        }
        if (-not [string]::IsNullOrWhiteSpace($publisherDisplayName)) {
            $publisherNode = (Get-AgentMailManifestNode -Parent $properties -XPath "*[local-name()='PublisherDisplayName']" -ManifestPath $ManifestPath -Description 'Properties/PublisherDisplayName').Node
            if ([string]$publisherNode.InnerText -ne $publisherDisplayName) {
                throw "Unexpected publisher display name '$([string]$publisherNode.InnerText)' in $ManifestPath (expected '$publisherDisplayName')."
            }
        }
    }

    $appModes = [ordered]@{ App = 'Mail'; CalendarApp = 'Calendar'; ContactsApp = 'People'; ToDoApp = 'Tasks' }
    $notificationIds = Get-AgentMailProfileValue $Profile 'NotificationActivatorIds'
    $applications = $package.SelectSingleNode("*[local-name()='Applications']")
    foreach ($appId in $appModes.Keys) {
        $mode = $appModes[$appId]
        $app = $null
        if ($null -ne $applications) {
            $app = $applications.SelectSingleNode("*[local-name()='Application'][@Id='$appId']")
        }
        if ($null -eq $app) {
            throw "Deployable AppX manifest $ManifestPath is missing application '$appId'."
        }
        if ($null -ne $displayNames) {
            $appDisplayName = [string](Get-AgentMailProfileValue $displayNames $mode)
            if (-not [string]::IsNullOrWhiteSpace($appDisplayName)) {
                $visual = (Get-AgentMailManifestNode -Parent $app -XPath "*[local-name()='VisualElements']" -ManifestPath $ManifestPath -Description "application $appId VisualElements").Node
                if ($visual.GetAttribute('DisplayName') -ne $appDisplayName) {
                    throw "Unexpected display name '$($visual.GetAttribute('DisplayName'))' for $appId in $ManifestPath (expected '$appDisplayName')."
                }
                foreach ($extension in @($app.SelectNodes(".//*[local-name()='AppExtension'][@Name='com.microsoft.windows.widgets']"))) {
                    if ($extension.GetAttribute('DisplayName') -ne $appDisplayName) {
                        throw "Unexpected widget extension display name '$($extension.GetAttribute('DisplayName'))' for $appId in $ManifestPath (expected '$appDisplayName')."
                    }
                }
                foreach ($definition in @($app.SelectNodes(".//*[local-name()='WidgetProvider']//*[local-name()='Definition']"))) {
                    $widgetMode = switch ($definition.GetAttribute('Id')) {
                        'Wino_Mail' { 'Mail' }
                        'Wino_Calendar' { 'Calendar' }
                        'Wino_People' { 'People' }
                        'Wino_ToDo' { 'Tasks' }
                        default { $null }
                    }
                    if ($null -eq $widgetMode) { continue }
                    $expectedWidgetName = [string](Get-AgentMailProfileValue $displayNames $widgetMode)
                    if ([string]::IsNullOrWhiteSpace($expectedWidgetName)) { continue }
                    if ($definition.GetAttribute('DisplayName') -ne $expectedWidgetName) {
                        throw "Unexpected widget display name '$($definition.GetAttribute('DisplayName'))' in $ManifestPath (expected '$expectedWidgetName')."
                    }
                    foreach ($screenshot in @($definition.SelectNodes(".//*[local-name()='Screenshot']"))) {
                        if ($screenshot.GetAttribute('DisplayAltText') -ne $expectedWidgetName) {
                            throw "Unexpected widget screenshot display text '$($screenshot.GetAttribute('DisplayAltText'))' in $ManifestPath (expected '$expectedWidgetName')."
                        }
                    }
                }
            }
        }
        if ($null -ne $notificationIds) {
            $notificationId = [string](Get-AgentMailProfileMapValue $notificationIds $mode)
            if (-not [string]::IsNullOrWhiteSpace($notificationId)) {
                $toasts = @($app.SelectNodes(".//*[local-name()='ToastNotificationActivation']"))
                if ($toasts.Count -eq 0) {
                    throw "Deployable AppX manifest $ManifestPath is missing the toast activator for $appId."
                }
                foreach ($toast in $toasts) {
                    $actualId = $toast.GetAttribute('ToastActivatorCLSID')
                    if ($actualId -ne $notificationId) {
                        throw "Unexpected toast activator '$actualId' for $appId in $ManifestPath (expected '$notificationId')."
                    }
                }
            }
        }
    }

    $startupTaskId = [string](Get-AgentMailProfileValue $Profile 'StartupTaskId')
    $startupTasks = @($package.SelectNodes(".//*[local-name()='StartupTask']"))
    if (-not [string]::IsNullOrWhiteSpace($startupTaskId) -or $null -ne $displayNames) {
        if (-not [string]::IsNullOrWhiteSpace($startupTaskId) -and $startupTasks.Count -eq 0) {
            throw "Deployable AppX manifest $ManifestPath is missing the startup task '$startupTaskId'."
        }
        foreach ($task in $startupTasks) {
            if (-not [string]::IsNullOrWhiteSpace($startupTaskId) -and $task.GetAttribute('TaskId') -ne $startupTaskId) {
                throw "Unexpected startup task ID '$($task.GetAttribute('TaskId'))' in $ManifestPath (expected '$startupTaskId')."
            }
            if ($null -ne $displayNames) {
                $appNode = $task.ParentNode
                while ($null -ne $appNode -and $appNode.LocalName -ne 'Application') { $appNode = $appNode.ParentNode }
                if ($null -ne $appNode) {
                    $mode = $appModes[$appNode.GetAttribute('Id')]
                    if ($null -ne $mode) {
                        $appDisplayName = [string](Get-AgentMailProfileValue $displayNames $mode)
                        if (-not [string]::IsNullOrWhiteSpace($appDisplayName)) {
                            $expectedStartupName = "$appDisplayName Startup Service"
                            if ($task.GetAttribute('DisplayName') -ne $expectedStartupName) {
                                throw "Unexpected startup task display name '$($task.GetAttribute('DisplayName'))' in $ManifestPath (expected '$expectedStartupName')."
                            }
                        }
                    }
                }
            }
        }
    }

    $protocolNames = Get-AgentMailProfileValue $Profile 'ProtocolNames'
    $protocolDisplayNames = Get-AgentMailProfileValue $Profile 'ProtocolDisplayNames'
    if ($null -ne $protocolNames -or $null -ne $protocolDisplayNames) {
        $actualProtocols = @{}
        foreach ($protocol in @($package.SelectNodes(".//*[local-name()='Protocol']"))) {
            $protocolName = $protocol.GetAttribute('Name')
            if ([string]::IsNullOrWhiteSpace($protocolName)) {
                throw "Deployable AppX manifest $ManifestPath has a protocol without a name."
            }
            $actualProtocols[$protocolName] = $protocol
        }
        $replacements = @{}
        foreach ($entry in @(Get-AgentMailProfileMapEntries $protocolNames)) {
            if ([string]::IsNullOrWhiteSpace($entry.Name) -or [string]::IsNullOrWhiteSpace($entry.Value)) {
                throw 'Debug release profile contains an empty protocol mapping.'
            }
            $replacements[$entry.Name] = $entry.Value
            if ($entry.Value -ne $entry.Name -and $actualProtocols.ContainsKey($entry.Name)) {
                throw "Protocol '$($entry.Name)' was not replaced in $ManifestPath (expected '$($entry.Value)')."
            }
            if (-not $actualProtocols.ContainsKey($entry.Value)) {
                throw "Deployable AppX manifest $ManifestPath is missing protocol '$($entry.Value)'."
            }
        }
        foreach ($entry in @(Get-AgentMailProfileMapEntries $protocolDisplayNames)) {
            if ([string]::IsNullOrWhiteSpace($entry.Value)) {
                throw "Debug release profile contains an empty protocol display name for '$($entry.Name)'."
            }
            $actualName = if ($replacements.ContainsKey($entry.Name)) { $replacements[$entry.Name] } else { $entry.Name }
            if (-not $actualProtocols.ContainsKey($actualName)) {
                throw "Deployable AppX manifest $ManifestPath is missing protocol '$actualName'."
            }
            $displayNode = $actualProtocols[$actualName].SelectSingleNode("*[local-name()='DisplayName']")
            if ($null -eq $displayNode -or [string]$displayNode.InnerText -ne $entry.Value) {
                $actualDisplay = if ($null -eq $displayNode) { '<missing>' } else { [string]$displayNode.InnerText }
                throw "Unexpected protocol display name '$actualDisplay' for '$actualName' in $ManifestPath (expected '$($entry.Value)')."
            }
        }
    }

    $expectedClassIds = [Collections.Generic.List[string]]::new()
    $expectedToastIds = [Collections.Generic.List[string]]::new()
    if ($null -ne $notificationIds) {
        foreach ($entry in @(Get-AgentMailProfileMapEntries $notificationIds)) {
            if (-not [string]::IsNullOrWhiteSpace($entry.Value)) {
                $expectedClassIds.Add($entry.Value)
                $expectedToastIds.Add($entry.Value.ToLowerInvariant())
            }
        }
    }
    $startupActivatorId = [string](Get-AgentMailProfileValue $Profile 'StartupTaskActivatorId')
    if (-not [string]::IsNullOrWhiteSpace($startupActivatorId)) {
        $expectedClassIds.Add($startupActivatorId)
    }
    $widgetProviderId = [string](Get-AgentMailProfileValue $Profile 'WidgetProviderId')
    if (-not [string]::IsNullOrWhiteSpace($widgetProviderId)) {
        $expectedClassIds.Add($widgetProviderId)
        $widgetInstances = @($package.SelectNodes(".//*[local-name()='CreateInstance']"))
        if ($widgetInstances.Count -eq 0) {
            throw "Deployable AppX manifest $ManifestPath is missing the widget provider activation."
        }
        foreach ($instance in $widgetInstances) {
            if ($instance.GetAttribute('ClassId') -ne $widgetProviderId) {
                throw "Unexpected widget provider class '$($instance.GetAttribute('ClassId'))' in $ManifestPath (expected '$widgetProviderId')."
            }
        }
    }
    if ($expectedClassIds.Count -gt 0) {
        $actualClassIds = @($package.SelectNodes(".//*[local-name()='Class']") | ForEach-Object { $_.GetAttribute('Id') } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        $expectedSet = @($expectedClassIds | ForEach-Object { $_.ToLowerInvariant() } | Sort-Object -Unique)
        $actualSet = @($actualClassIds | ForEach-Object { $_.ToLowerInvariant() } | Sort-Object -Unique)
        if ($expectedSet.Count -ne $actualSet.Count -or @(Compare-Object $expectedSet $actualSet).Count -gt 0) {
            throw "Unexpected COM class IDs in $ManifestPath (expected '$($expectedSet -join ', ')'; found '$($actualSet -join ', ')')."
        }
    }
    if ($expectedToastIds.Count -gt 0) {
        $actualToastIds = @($package.SelectNodes(".//*[local-name()='ToastNotificationActivation']") | ForEach-Object { $_.GetAttribute('ToastActivatorCLSID').ToLowerInvariant() } | Sort-Object -Unique)
        $expectedSet = @($expectedToastIds | Sort-Object -Unique)
        if ($expectedSet.Count -ne $actualToastIds.Count -or @(Compare-Object $expectedSet $actualToastIds).Count -gt 0) {
            throw "Unexpected toast activators in $ManifestPath (expected '$($expectedSet -join ', ')'; found '$($actualToastIds -join ', ')')."
        }
    }
}

function Assert-AgentMailManifestIdentity {
    param(
        [Parameter(Mandatory)][string]$ManifestPath,
        [Parameter(Mandatory)][string]$ExpectedName,
        [Parameter(Mandatory)][string]$ExpectedPublisher,
        [object]$Profile = $null
    )
    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        throw "Deployable AppX manifest not found: $ManifestPath"
    }
    try {
        [xml]$manifest = Get-Content -LiteralPath $ManifestPath -Raw -Encoding utf8
    } catch {
        throw "Deployable AppX manifest is not valid XML: $ManifestPath ($($_.Exception.Message))"
    }
    if ($null -eq $manifest.DocumentElement -or $manifest.DocumentElement.LocalName -ne 'Package') {
        throw "Deployable AppX manifest $ManifestPath has no Package root element."
    }
    $package = $manifest.DocumentElement
    $identity = $package.SelectSingleNode("*[local-name()='Identity']")
    if ($null -eq $identity) {
        throw "Deployable AppX manifest $ManifestPath is missing its Identity element."
    }
    $identityName = [string]$identity.GetAttribute('Name')
    $identityPublisher = [string]$identity.GetAttribute('Publisher')
    if ($identityName -ne $ExpectedName) {
        throw "Unexpected package identity '$identityName' in $ManifestPath (expected '$ExpectedName')."
    }
    if ($identityPublisher -ne $ExpectedPublisher) {
        throw "Unexpected package publisher '$identityPublisher' in $ManifestPath (expected '$ExpectedPublisher')."
    }
    if ($null -ne $Profile) {
        Assert-AgentMailManifestProfileFields -Manifest $manifest -ManifestPath $ManifestPath -Profile $Profile
    }
}

function Resolve-AgentMailOutputPath {
    param([Parameter(Mandatory)][string]$BasePath, [Parameter(Mandatory)][string]$Path)
    if ([IO.Path]::IsPathRooted($Path)) { return [IO.Path]::GetFullPath($Path) }
    return [IO.Path]::GetFullPath((Join-Path $BasePath $Path))
}

function Assert-AgentMailDeployableOutput {
    param(
        [Parameter(Mandatory)][string]$OutputPath,
        [Parameter(Mandatory)][string]$SourceProfilePath,
        [Parameter(Mandatory)][object]$Profile,
        [Parameter(Mandatory)][string]$ExpectedName,
        [Parameter(Mandatory)][string]$ExpectedPublisher
    )
    $manifestPath = Join-Path $OutputPath 'AppxManifest.xml'
    $outputProfilePath = Join-Path $OutputPath 'release-profile.json'
    $recipePath = Join-Path $OutputPath 'Wino.Mail.WinUI.build.appxrecipe'

    Assert-AgentMailManifestIdentity -ManifestPath $manifestPath -ExpectedName $ExpectedName -ExpectedPublisher $ExpectedPublisher -Profile $Profile
    Assert-AgentMailReleaseProfile -ProfilePath $outputProfilePath -SourceProfilePath $SourceProfilePath -ExpectedName $ExpectedName -ExpectedPublisher $ExpectedPublisher

    if (-not (Test-Path -LiteralPath $recipePath -PathType Leaf)) {
        throw "WinApp build recipe not found: $recipePath. Rebuild the project or remove stale output before launching."
    }
    try {
        [xml]$recipe = Get-Content -LiteralPath $recipePath -Raw -Encoding utf8
    } catch {
        throw "WinApp build recipe is not valid XML: $recipePath ($($_.Exception.Message))"
    }
    if ($null -eq $recipe.DocumentElement) {
        throw "WinApp build recipe $recipePath has no root element."
    }
    $recipeRoot = $recipe.DocumentElement

    $manifestNodes = @($recipeRoot.SelectNodes(".//*[local-name()='AppXManifest']"))
    if ($manifestNodes.Count -ne 1) {
        throw "WinApp build recipe $recipePath must reference exactly one AppXManifest (found $($manifestNodes.Count))."
    }
    $recipeManifestRaw = [string]$manifestNodes[0].GetAttribute('Include')
    if ([string]::IsNullOrWhiteSpace($recipeManifestRaw)) {
        throw "WinApp build recipe $recipePath has an AppXManifest without an Include path."
    }
    $recipeManifestPath = Resolve-AgentMailOutputPath -BasePath $OutputPath -Path $recipeManifestRaw
    if (-not [string]::Equals($recipeManifestPath, [IO.Path]::GetFullPath($manifestPath), [StringComparison]::OrdinalIgnoreCase)) {
        throw "WinApp build recipe $recipePath references AppX manifest $recipeManifestPath instead of $manifestPath."
    }

    $profileEntries = @($recipeRoot.SelectNodes(".//*[local-name()='AppxPackagedFile']") | Where-Object {
        $packagePathNode = $_.SelectSingleNode("*[local-name()='PackagePath']")
        $null -ne $packagePathNode -and ([string]$packagePathNode.InnerText).Trim() -eq 'release-profile.json'
    })
    if ($profileEntries.Count -ne 1) {
        throw "WinApp build recipe $recipePath must package exactly one release-profile.json (found $($profileEntries.Count))."
    }
    $recipeProfileRaw = [string]$profileEntries[0].GetAttribute('Include')
    if ([string]::IsNullOrWhiteSpace($recipeProfileRaw)) {
        throw "WinApp build recipe $recipePath has a release-profile entry without an Include path."
    }
    $recipeProfilePath = Resolve-AgentMailOutputPath -BasePath $OutputPath -Path $recipeProfileRaw
    Assert-AgentMailReleaseProfile -ProfilePath $recipeProfilePath -SourceProfilePath $SourceProfilePath -ExpectedName $ExpectedName -ExpectedPublisher $ExpectedPublisher

    $recipeNameNode = $recipeRoot.SelectSingleNode(".//*[local-name()='PackageIdentityName']")
    if ($null -ne $recipeNameNode) {
        $recipeName = ([string]$recipeNameNode.InnerText).Trim()
        if ($recipeName -ne $ExpectedName) {
            throw "WinApp build recipe $recipePath has package identity '$recipeName' (expected '$ExpectedName')."
        }
    }
    $recipePublisherNode = $recipeRoot.SelectSingleNode(".//*[local-name()='PackageIdentityPublisher']")
    if ($null -ne $recipePublisherNode) {
        $recipePublisher = ([string]$recipePublisherNode.InnerText).Trim()
        if ($recipePublisher -ne $ExpectedPublisher) {
            throw "WinApp build recipe $recipePath has package publisher '$recipePublisher' (expected '$ExpectedPublisher')."
        }
    }

    $layoutNode = $recipeRoot.SelectSingleNode(".//*[local-name()='LayoutDir']")
    if ($null -ne $layoutNode) {
        $layoutRaw = ([string]$layoutNode.InnerText).Trim()
        if ([string]::IsNullOrWhiteSpace($layoutRaw)) {
            throw "WinApp build recipe $recipePath has no LayoutDir."
        }
        $layoutDirectory = Resolve-AgentMailOutputPath -BasePath $OutputPath -Path $layoutRaw
        if (Test-Path -LiteralPath $layoutDirectory -PathType Container) {
            try {
                Assert-AgentMailManifestIdentity -ManifestPath (Join-Path $layoutDirectory 'AppxManifest.xml') -ExpectedName $ExpectedName -ExpectedPublisher $ExpectedPublisher -Profile $Profile
                Assert-AgentMailReleaseProfile -ProfilePath (Join-Path $layoutDirectory 'release-profile.json') -SourceProfilePath $SourceProfilePath -ExpectedName $ExpectedName -ExpectedPublisher $ExpectedPublisher
            } catch {
                throw "Deployment layout in $layoutDirectory is stale or invalid: $($_.Exception.Message) Rebuild or remove stale output before launching."
            }
        }
    }
}

function Get-AgentMailManifestExecutableNames {
    param(
        [Parameter(Mandatory)][xml]$Manifest,
        [Parameter(Mandatory)][string]$ManifestPath
    )
    $names = [Collections.Generic.List[string]]::new()
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($node in @($Manifest.SelectNodes("//*[@Executable]"))) {
        $raw = [string]$node.GetAttribute('Executable')
        if ([string]::IsNullOrWhiteSpace($raw)) { continue }
        $leaf = ($raw.Trim().Trim('"') -split '[\\/]')[-1].Trim()
        if ([string]::IsNullOrWhiteSpace($leaf) -or $leaf.Contains('$')) { continue }
        if ($seen.Add($leaf)) { $names.Add($leaf) }
    }
    if ($names.Count -eq 0) {
        throw "Manifest $ManifestPath declares no executable names for package process preflight."
    }
    return @($names)
}

function Test-AgentMailProcessMatchesExecutableName {
    param(
        [AllowNull()][AllowEmptyString()][string]$ProcessName,
        [AllowEmptyCollection()][string[]]$ExecutableNames = @()
    )
    if ([string]::IsNullOrWhiteSpace($ProcessName)) { return $false }
    $candidate = $ProcessName.Trim()
    if ($candidate.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) {
        $candidate = $candidate.Substring(0, $candidate.Length - 4)
    }
    foreach ($executableName in $ExecutableNames) {
        if ([string]::IsNullOrWhiteSpace($executableName)) { continue }
        $leaf = ($executableName.Trim().Trim('"') -split '[\\/]')[-1].Trim()
        if ([string]::IsNullOrWhiteSpace($leaf)) { continue }
        if ($leaf.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) {
            $leaf = $leaf.Substring(0, $leaf.Length - 4)
        }
        if ([string]::Equals($candidate, $leaf, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}

function Assert-AgentMailPackagePreflight {
    param(
        [Parameter(Mandatory)][string]$PackageName,
        [Parameter(Mandatory)][string]$ExpectedPublisher,
        [AllowEmptyCollection()][object[]]$RegisteredPackages = @(),
        [AllowEmptyCollection()][object[]]$RunningProcesses = @(),
        [AllowEmptyCollection()][string[]]$ExecutableNames = @()
    )
    $matching = @($RegisteredPackages | Where-Object { $_.Name -eq $PackageName })
    if ($matching.Count -eq 0) {
        Write-Host "Agent Mail: no registered package named '$PackageName'; first-time registration will be allowed."
        return
    }
    foreach ($package in $matching) {
        if ([string]$package.Publisher -ne $ExpectedPublisher) {
            throw "Registered package '$PackageName' has publisher '$($package.Publisher)'; expected '$ExpectedPublisher'. Deployment was not attempted."
        }
        if (-not $package.IsDevelopmentMode) {
            throw "Registered package '$PackageName' is not a development registration. Deployment was not attempted."
        }
        if ([string]$package.SignatureKind -ne 'None') {
            throw "Registered package '$PackageName' is signed (SignatureKind '$($package.SignatureKind)'), not an unsigned development registration. Deployment was not attempted."
        }
        if ([string]::IsNullOrWhiteSpace([string]$package.InstallLocation)) {
            throw "Registered package '$PackageName' has no install location. Deployment was not attempted."
        }
    }
    $prefixes = [Collections.Generic.List[string]]::new()
    foreach ($package in $matching) {
        $prefixes.Add(([string]$package.InstallLocation).TrimEnd('\', '/') + '\')
    }
    $locked = [Collections.Generic.List[string]]::new()
    $uninspectable = [Collections.Generic.List[string]]::new()
    foreach ($process in $RunningProcesses) {
        if ($null -eq $process) { continue }
        $processName = $null
        $processId = $null
        try { $processName = [string]$process.ProcessName } catch { $processName = $null }
        try { $processId = $process.Id } catch { $processId = $null }
        $path = $null
        try {
            $pathValue = $process.Path
            if ($null -ne $pathValue) { $path = [string]$pathValue }
        } catch {
            $path = $null
        }
        if (-not [string]::IsNullOrWhiteSpace($path)) {
            foreach ($prefix in $prefixes) {
                if ($path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                    $entry = "$processName (PID $processId)"
                    if (-not $locked.Contains($entry)) { $locked.Add($entry) }
                    break
                }
            }
            continue
        }
        if (-not (Test-AgentMailProcessMatchesExecutableName -ProcessName $processName -ExecutableNames $ExecutableNames)) { continue }
        $displayName = if ([string]::IsNullOrWhiteSpace($processName)) { '<unknown process>' } else { $processName }
        $displayId = if ($null -eq $processId) { '?' } else { [string]$processId }
        $entry = "$displayName (PID $displayId)"
        if (-not $uninspectable.Contains($entry)) { $uninspectable.Add($entry) }
    }
    if ($uninspectable.Count -gt 0) {
        throw "Could not inspect the executable path of running process(es): $($uninspectable -join ', '). Their names match executables declared by the package manifest, so they may belong to Agent Mail. Close Agent Mail and its notification and widget hosts before running this script; nothing was stopped and deployment was not attempted."
    }
    if ($locked.Count -gt 0) {
        throw "Agent Mail is still running: $($locked -join ', '). Close Agent Mail and its notification and widget hosts before running this script; nothing was stopped and deployment was not attempted."
    }
}

function Invoke-AgentMail {
    $root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path
    $project = 'src/Wino.Mail.WinUI/Wino.Mail.WinUI.csproj'
    $projectPath = Join-Path $root $project
    $profilePath = Join-Path $root 'src/Wino.Mail.WinUI/release-profile.Debug.json'
    $localDotnetRoot = 'D:\AgentWork\Tools\dotnet-11'

    try {
        [xml]$projectXml = Get-Content -LiteralPath $projectPath -Raw -Encoding utf8
    } catch {
        throw "Cannot read project file $projectPath ($($_.Exception.Message))"
    }
    $frameworkNode = $projectXml.SelectSingleNode('/Project/PropertyGroup/TargetFramework')
    if ($null -eq $frameworkNode -or [string]::IsNullOrWhiteSpace([string]$frameworkNode.InnerText)) {
        throw "Project $projectPath does not define TargetFramework."
    }
    $framework = ([string]$frameworkNode.InnerText).Trim()
    $outputPath = Join-Path $root "src/Wino.Mail.WinUI/bin/x64/Debug/$framework/win-x64"

    $identity = Get-AgentMailDebugIdentity -ProfilePath $profilePath
    $profile = Read-AgentMailProfileFile -ProfilePath $profilePath -Description 'Debug release profile'
    $sourceManifestPath = Join-Path $root 'src/Wino.Mail.WinUI/Package.appxmanifest'
    try {
        [xml]$sourceManifest = Get-Content -LiteralPath $sourceManifestPath -Raw -Encoding utf8
    } catch {
        throw "Cannot read package manifest $sourceManifestPath ($($_.Exception.Message))"
    }
    $sourceExecutableNames = @(Get-AgentMailManifestExecutableNames -Manifest $sourceManifest -ManifestPath $sourceManifestPath)
    Assert-AgentMailPackagePreflight -PackageName $identity.Name -ExpectedPublisher $identity.Publisher -RegisteredPackages @(Get-AppxPackage -Name $identity.Name) -RunningProcesses @(Get-Process) -ExecutableNames $sourceExecutableNames

    $oldDotnetRoot = [Environment]::GetEnvironmentVariable('DOTNET_ROOT', 'Process')
    $oldPath = [Environment]::GetEnvironmentVariable('Path', 'Process')

    Push-Location -LiteralPath $root
    try {
        $dotnet = 'dotnet'
        if (Test-Path -LiteralPath $localDotnetRoot -PathType Container) {
            $dotnet = Join-Path $localDotnetRoot 'dotnet.exe'
            if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) {
                throw "dotnet.exe not found in $localDotnetRoot"
            }
            $env:DOTNET_ROOT = $localDotnetRoot
            $env:Path = "$localDotnetRoot;$env:Path"
        }

        & $dotnet build $project -c Debug -p:Platform=x64 -p:RuntimeIdentifier=win-x64
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet build failed with exit code $LASTEXITCODE."
        }

        Assert-AgentMailDeployableOutput -OutputPath $outputPath -SourceProfilePath $profilePath -Profile $profile -ExpectedName $identity.Name -ExpectedPublisher $identity.Publisher

        $deployableManifestPath = Join-Path $outputPath 'AppxManifest.xml'
        try {
            [xml]$deployableManifest = Get-Content -LiteralPath $deployableManifestPath -Raw -Encoding utf8
        } catch {
            throw "Cannot read deployable AppX manifest $deployableManifestPath for process preflight ($($_.Exception.Message))"
        }
        $deployableExecutableNames = @(Get-AgentMailManifestExecutableNames -Manifest $deployableManifest -ManifestPath $deployableManifestPath)
        Assert-AgentMailPackagePreflight -PackageName $identity.Name -ExpectedPublisher $identity.Publisher -RegisteredPackages @(Get-AppxPackage -Name $identity.Name) -RunningProcesses @(Get-Process) -ExecutableNames $deployableExecutableNames

        & winapp run $project -c Debug --arch x64 --no-build --detach
        if ($LASTEXITCODE -ne 0) {
            throw "winapp run failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
        [Environment]::SetEnvironmentVariable('DOTNET_ROOT', $oldDotnetRoot, 'Process')
        [Environment]::SetEnvironmentVariable('Path', $oldPath, 'Process')
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    Invoke-AgentMail
}