using System.Globalization;
using Jellyfin.Plugin.PushNotifications.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.PushNotifications;

/// <summary>
/// Push Notifications (formerly "Next Episode Alerts"): push notifications to Streamyfin and JellyTV
/// <list type="bullet">
///   <item>when a new episode of a series the user is following arrives (like Plex), and</item>
///   <item>when something the user requested in Seerr becomes available.</item>
/// </list>
/// Keeps the plugin id of Next Episode Alerts, so Jellyfin treats this as an upgrade.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>Configuration file name of the old "Next Episode Alerts" plugin.</summary>
    private const string LegacyConfigFile = "Jellyfin.Plugin.NextEpisodeAlerts.xml";

    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        MigrateLegacyConfiguration(applicationPaths);
    }

    /// <summary>Gets the singleton instance.</summary>
    public static Plugin? Instance { get; private set; }

    /// <summary>Gets the current configuration, or defaults when the plugin is not loaded yet.</summary>
    public static PluginConfiguration Config => Instance?.Configuration ?? new PluginConfiguration();

    /// <inheritdoc />
    public override string Name => "Push Notifications";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("a7c3e9f2-5b1d-4e8a-9c6f-2d4b8e1f7a35");

    /// <inheritdoc />
    public override string Description =>
        "Push notifications via Streamyfin and JellyTV for new episodes of series you watch and for your Seerr requests.";

    /// <summary>
    /// The configuration file is named after the assembly, so the rename would lose the settings of
    /// Next Episode Alerts. Copy them over once. The XML root (PluginConfiguration) is unchanged.
    /// </summary>
    private void MigrateLegacyConfiguration(IApplicationPaths applicationPaths)
    {
        try
        {
            var legacy = Path.Combine(applicationPaths.PluginConfigurationsPath, LegacyConfigFile);
            if (!File.Exists(ConfigurationFilePath) && File.Exists(legacy))
            {
                File.Copy(legacy, ConfigurationFilePath);
            }
        }
        catch (IOException)
        {
            // Defaults are fine; the admin can set them again.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = string.Format(
                CultureInfo.InvariantCulture,
                "{0}.Configuration.configPage.html",
                GetType().Namespace)
        };
    }
}
