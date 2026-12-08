using MediaBrowser.Common.Plugins;
using System.IO;

namespace Jellyfin.Plugin.OriginalLanguage;

public sealed class Plugin : BasePlugin
{
    public Plugin()
    {
        var assembly = typeof(Plugin).Assembly;
        SetAttributes(assembly.Location, Path.GetDirectoryName(assembly.Location)!, assembly.GetName().Version!);
    }

    public override Guid Id => new("3bbbd7e4-30b4-4dad-a60a-9d53963edcce");

    public override string Name => "Original Language Metadata";

    public override string Description => "Fetch movie metadata in the verified TMDb original language.";
}
