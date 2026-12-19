using System.Collections.ObjectModel;
using System.Text.Json;

namespace Wino.NotificationHost.Contracts;

/// <summary>Package-owned metadata shared by the UI and all notification processes.</summary>
public sealed class ReleaseIdentity
{
    private static ReleaseIdentity? _current;
    public static ReleaseIdentity Current => _current ?? throw new InvalidOperationException("Release identity has not been initialized.");

    public string Distribution { get; }
    public bool IsAgentMail => Distribution is "Debug" or "AgentMailSideload";
    public string PackageFamilyName { get; }
    public string MailDisplayName => DisplayNames["Mail"];
    public IReadOnlyDictionary<string, string> DisplayNames { get; }
    public IReadOnlyDictionary<string, Guid> NotificationActivatorIds { get; }
    /// <summary>COM class of the session-start background task, hosted by the Mail application itself.</summary>
    public Guid StartupTaskActivatorId { get; }
    /// <summary>COM class of the Widgets Board provider, hosted by Wino.WidgetHost.</summary>
    public Guid WidgetProviderId { get; }
    /// <summary>Manifest StartupTask ID, unique for the development package.</summary>
    public string StartupTaskId { get; }
    /// <summary>Protocol scheme overrides applied to the manifest, keyed by the canonical scheme.</summary>
    public IReadOnlyDictionary<string, string> ProtocolNames { get; }
    public string SingleInstanceKey => $"WinoMail.{PackageFamilyName}.SingleInstance";
    public string MailHostMutexName => $"Local\\WinoMail.{PackageFamilyName}.MailHostRunning";
    public string AlternateModeEventName => $"Local\\WinoMail.{PackageFamilyName}.ForceAlternateMode";

    private ReleaseIdentity(string distribution, string familyName, Dictionary<string, string> names, Dictionary<string, Guid> ids, Guid startupTaskActivatorId, Guid widgetProviderId, string startupTaskId, Dictionary<string, string> protocolNames)
    {
        Distribution = distribution;
        PackageFamilyName = familyName;
        DisplayNames = new ReadOnlyDictionary<string, string>(names);
        NotificationActivatorIds = new ReadOnlyDictionary<string, Guid>(ids);
        StartupTaskActivatorId = startupTaskActivatorId;
        WidgetProviderId = widgetProviderId;
        StartupTaskId = startupTaskId;
        ProtocolNames = new ReadOnlyDictionary<string, string>(protocolNames);
    }

    public string GetProtocolScheme(string canonicalScheme)
        => ProtocolNames.TryGetValue(canonicalScheme, out var scheme) ? scheme : canonicalScheme;

    public bool MatchesProtocolScheme(string? scheme, string canonicalScheme)
        => !string.IsNullOrWhiteSpace(scheme) &&
           (string.Equals(scheme, canonicalScheme, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(scheme, GetProtocolScheme(canonicalScheme), StringComparison.OrdinalIgnoreCase));

    public Uri NormalizeProtocolUri(Uri uri, string canonicalScheme)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || !MatchesProtocolScheme(uri.Scheme, canonicalScheme))
            return uri;
        if (string.Equals(uri.Scheme, canonicalScheme, StringComparison.OrdinalIgnoreCase))
            return uri;

        var separatorIndex = uri.AbsoluteUri.IndexOf(':');
        return separatorIndex < 0
            ? uri
            : new Uri(canonicalScheme + uri.AbsoluteUri[separatorIndex..]);
    }

    public static void Initialize(string directory, string packageName, string publisher, string familyName)
        => _current = Load(Path.Combine(directory, "release-profile.json"), packageName, publisher, familyName);

    public static ReleaseIdentity Load(string path, string packageName, string publisher, string familyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(familyName);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var distribution = root.GetProperty("Distribution").GetString();
        var expectedName = distribution switch
        {
            "Store" => "58272BurakKSE.WinoMailPreview",
            "Sideload" => "WinoMail.Sideload",
            "Beta" => "WinoMail.Beta",
            "AgentMailSideload" => "AgentWork.AgentMail",
            "Debug" => "AgentWork.AgentMail.Debug",
            _ => throw new InvalidDataException("Unknown release distribution.")
        };

        if (packageName != expectedName || root.GetProperty("PackageName").GetString() != packageName ||
            root.GetProperty("Publisher").GetString() != publisher)
            throw new InvalidDataException("The release profile does not match the installed package identity.");

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var entry in new[] { "Mail", "Calendar", "People", "Tasks" })
        {
            var name = root.GetProperty("DisplayNames").GetProperty(entry).GetString();
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("An application display name is missing.");

            names.Add(entry, name);
            var id = root.GetProperty("NotificationActivatorIds").GetProperty(entry).GetGuid();
            if (id == Guid.Empty || ids.ContainsValue(id))
                throw new InvalidDataException("Notification activator IDs must be nonempty and distinct.");

            ids.Add(entry, id);
        }

        var startupTaskActivatorId = root.GetProperty("StartupTaskActivatorId").GetGuid();
        if (startupTaskActivatorId == Guid.Empty || ids.ContainsValue(startupTaskActivatorId))
            throw new InvalidDataException("The startup task activator ID must be nonempty and distinct from the notification activator IDs.");

        var widgetProviderId = root.GetProperty("WidgetProviderId").GetGuid();
        if (widgetProviderId == Guid.Empty || widgetProviderId == startupTaskActivatorId || ids.ContainsValue(widgetProviderId))
            throw new InvalidDataException("The widget provider ID must be nonempty and distinct from the other activator IDs.");

        var startupTaskId = "WinoStartupId";
        if (root.TryGetProperty("StartupTaskId", out var startupTaskIdElement))
        {
            var value = startupTaskIdElement.GetString();
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidDataException("The startup task ID is missing.");
            startupTaskId = value;
        }

        var protocolNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("ProtocolNames", out var protocolNamesElement))
        {
            if (protocolNamesElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The protocol names must be an object.");

            foreach (var entry in protocolNamesElement.EnumerateObject())
            {
                var value = entry.Value.GetString();
                if (string.IsNullOrWhiteSpace(value))
                    throw new InvalidDataException("A protocol name is missing.");
                protocolNames[entry.Name] = value;
            }

            if (protocolNames.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != protocolNames.Count)
                throw new InvalidDataException("Protocol names must be distinct.");
        }

        return new ReleaseIdentity(distribution!, familyName, names, ids, startupTaskActivatorId, widgetProviderId, startupTaskId, protocolNames);
    }
}
