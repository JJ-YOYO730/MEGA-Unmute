namespace MeetingAudioAgent.Core.TextProcessing;

public static class TextApiEndpoint
{
    public static Uri Resolve(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("请填写有效的 HTTPS 文字整理服务地址（不含密钥或查询参数）");
        var path = uri.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/chat/completions", StringComparison.Ordinal)) path += "/chat/completions";
        return new UriBuilder(uri) { Path = path, Query = "", Fragment = "" }.Uri;
    }
}
