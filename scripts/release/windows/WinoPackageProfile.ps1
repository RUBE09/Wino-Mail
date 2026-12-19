<#
.SYNOPSIS
Apply a release profile (identity, display names, protocol names, startup task ID, COM class IDs) to a Wino package manifest.
.DESCRIPTION
build-releases.ps1 dot-sources this file for the sideload channels. Debug builds of Wino.Mail.WinUI run it
with -ManifestPath, -ProfilePath and -OutputPath to give the development package its own identity.
It stays compatible with Windows PowerShell 5.1 because Visual Studio builds may not have PowerShell 7.
#>
[CmdletBinding()]
param(
    [string]$ManifestPath,
    [string]$ProfilePath,
    [string]$OutputPath
)

function Get-WidgetDefinitionMode {
    param([string]$DefinitionId)

    switch ($DefinitionId) {
        'Wino_Mail' { 'Mail' }
        'Wino_Calendar' { 'Calendar' }
        'Wino_People' { 'People' }
        'Wino_ToDo' { 'Tasks' }
        default { throw "Unknown widget definition: $DefinitionId" }
    }
}

function Get-ProfileProperty {
    param([object]$Profile, [string]$Name)

    $property = $Profile.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

function Get-ProfileMapValue {
    param([object]$Map, [string]$Name)

    if ($null -eq $Map) { return $null }
    if ($Map -is [System.Collections.IDictionary]) {
        foreach ($key in $Map.Keys) {
            if ([string]::Equals([string]$key, $Name, [System.StringComparison]::OrdinalIgnoreCase)) { return $Map[$key] }
        }
        return $null
    }
    foreach ($entry in $Map.PSObject.Properties) {
        if ([string]::Equals($entry.Name, $Name, [System.StringComparison]::OrdinalIgnoreCase)) { return $entry.Value }
    }
    return $null
}

function Set-WinoManifestProfile {
    param([xml]$Manifest, [object]$Profile)

    $Manifest.Package.Properties.DisplayName = $Profile.DisplayNames.Mail
    $publisherDisplayName = Get-ProfileProperty $Profile 'PublisherDisplayName'
    if ($null -ne $publisherDisplayName) {
        if ([string]::IsNullOrWhiteSpace([string]$publisherDisplayName)) { throw 'PublisherDisplayName is empty.' }
        $Manifest.Package.Properties.PublisherDisplayName = [string]$publisherDisplayName
    }

    $startupTaskId = Get-ProfileProperty $Profile 'StartupTaskId'
    if ($null -ne $startupTaskId) {
        if ([string]::IsNullOrWhiteSpace([string]$startupTaskId)) { throw 'StartupTaskId is empty.' }
        foreach ($startup in $Manifest.Package.SelectNodes(".//*[local-name()='StartupTask']")) {
            $startup.SetAttribute('TaskId', [string]$startupTaskId)
        }
    }

    $removeProtocolNames = Get-ProfileProperty $Profile 'RemoveProtocolNames'
    if ($null -ne $removeProtocolNames) {
        $namesToRemove = @($removeProtocolNames)
        foreach ($candidate in $namesToRemove) {
            if ([string]::IsNullOrWhiteSpace([string]$candidate)) { throw 'RemoveProtocolNames contains an empty protocol name.' }
        }
        foreach ($protocol in @($Manifest.Package.SelectNodes(".//*[local-name()='Protocol']"))) {
            $name = [string]$protocol.GetAttribute('Name')
            foreach ($candidate in $namesToRemove) {
                if ([string]::Equals([string]$candidate, $name, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $parent = $protocol.ParentNode
                    [void]$parent.RemoveChild($protocol)
                    if ($parent.LocalName -eq 'Extension' -and $parent.SelectNodes("*").Count -eq 0) {
                        [void]$parent.ParentNode.RemoveChild($parent)
                    }
                    break
                }
            }
        }
    }

    $protocolNames = Get-ProfileProperty $Profile 'ProtocolNames'
    $protocolDisplayNames = Get-ProfileProperty $Profile 'ProtocolDisplayNames'
    if ($null -ne $protocolNames -or $null -ne $protocolDisplayNames) {
        foreach ($protocol in $Manifest.Package.SelectNodes(".//*[local-name()='Protocol']")) {
            $name = [string]$protocol.GetAttribute('Name')
            $displayName = Get-ProfileMapValue $protocolDisplayNames $name
            if ($null -ne $displayName) {
                if ([string]::IsNullOrWhiteSpace([string]$displayName)) { throw "Protocol display name for $name is empty." }
                $node = $protocol.SelectSingleNode("*[local-name()='DisplayName']")
                if ($null -eq $node) { throw "Protocol $name has no DisplayName node." }
                $node.InnerText = [string]$displayName
            }
            $replacement = Get-ProfileMapValue $protocolNames $name
            if ($null -ne $replacement) {
                if ([string]::IsNullOrWhiteSpace([string]$replacement)) { throw "Protocol name for $name is empty." }
                $protocol.SetAttribute('Name', [string]$replacement)
            }
        }
    }

    $entries = @{ App = 'Mail'; CalendarApp = 'Calendar'; ContactsApp = 'People'; ToDoApp = 'Tasks' }
    foreach ($app in $Manifest.Package.Applications.Application) {
        $mode = $entries[[string]$app.Id]
        if (-not $mode) { throw "Unknown packaged application: $($app.Id)" }
        $name = $Profile.DisplayNames.$mode
        $visual = $app.SelectSingleNode("*[local-name()='VisualElements']")
        $visual.SetAttribute('DisplayName', $name)
        foreach ($startup in $app.SelectNodes(".//*[local-name()='StartupTask']")) { $startup.SetAttribute('DisplayName', "$name Startup Service") }
        foreach ($node in $app.SelectNodes(".//*[local-name()='ToastNotificationActivation']")) { $node.SetAttribute('ToastActivatorCLSID', $Profile.NotificationActivatorIds.$mode) }
        foreach ($node in $app.SelectNodes(".//*[local-name()='WidgetProvider']/*[local-name()='Activation']/*[local-name()='CreateInstance']")) { $node.SetAttribute('ClassId', $Profile.WidgetProviderId) }
        foreach ($extension in $app.SelectNodes(".//*[local-name()='AppExtension'][@Name='com.microsoft.windows.widgets']")) { $extension.SetAttribute('DisplayName', $name) }
        foreach ($definition in $app.SelectNodes(".//*[local-name()='WidgetProvider']//*[local-name()='Definition']")) {
            $widgetName = $Profile.DisplayNames.(Get-WidgetDefinitionMode $definition.GetAttribute('Id'))
            $definition.SetAttribute('DisplayName', $widgetName)
            foreach ($screenshot in $definition.SelectNodes(".//*[local-name()='Screenshot']")) { $screenshot.SetAttribute('DisplayAltText', $widgetName) }
        }
        foreach ($server in $app.SelectNodes(".//*[local-name()='ExeServer']")) {
            # The application itself hosts the session-start background task, Wino.WidgetHost the widget provider;
            # every other server is the notification host.
            $executable = $server.GetAttribute('Executable')
            $displayName, $classId = switch ($executable) {
                'Wino.Mail.WinUI.exe' { "$name startup service", $Profile.StartupTaskActivatorId }
                'Wino.WidgetHost.exe' { "$name widget provider", $Profile.WidgetProviderId }
                default { "$name notification host", $Profile.NotificationActivatorIds.$mode }
            }
            $server.SetAttribute('DisplayName', $displayName)
            foreach ($node in $server.SelectNodes("*[local-name()='Class']")) {
                $node.SetAttribute('Id', $classId)
                $node.SetAttribute('DisplayName', $displayName)
            }
        }
    }
}

if ($ManifestPath) {
    Set-StrictMode -Version Latest
    $ErrorActionPreference = 'Stop'
    if (-not $ProfilePath -or -not $OutputPath) { throw 'ProfilePath and OutputPath are required with ManifestPath.' }

    $manifest = New-Object xml
    $manifest.PreserveWhitespace = $true
    $manifest.LoadXml([IO.File]::ReadAllText($ManifestPath, [Text.Encoding]::UTF8))
    $releaseProfile = [IO.File]::ReadAllText($ProfilePath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    $manifest.Package.Identity.Name = [string]$releaseProfile.PackageName
    $manifest.Package.Identity.Publisher = [string]$releaseProfile.Publisher
    Set-WinoManifestProfile $manifest $releaseProfile

    $directory = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($OutputPath))
    [void][IO.Directory]::CreateDirectory($directory)
    $manifest.Save($OutputPath)
}
