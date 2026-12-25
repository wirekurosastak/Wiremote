using Wiremote.Platform;
using Wiremote.Protocol;

namespace Wiremote.Features;

public sealed class LinkFeature(IProcessLauncher launcher) : Feature
{
    /// <summary>Only plain web links. Anything else (file:, javascript:, custom schemes) could start programs.</summary>
    internal static Uri Parse(string text)
    {
        text = text.Trim();
        if (text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || !Uri.TryCreate(text, UriKind.Absolute, out var url)
            || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) || url.Host.Length == 0 || url.UserInfo.Length > 0)
            throw RequestException.Bad("only http and https links can be opened");
        return url;
    }

    public override void Register(Router router) => router.On("open_url", (c, m) =>
    {
        launcher.OpenUrl(Parse(m.Text("url", 4096)));
        Log.Info("LINK", $"\"{c.DeviceName}\" opened a link");
        c.Send(new { type = "done", id = m.Id });
    });
}
