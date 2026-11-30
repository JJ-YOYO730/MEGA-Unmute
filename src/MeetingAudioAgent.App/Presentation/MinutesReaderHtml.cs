using System.Globalization;
using System.Security.Cryptography;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Presentation;

internal static class MinutesReaderHtml
{
    public static (string Html, string Policy) Render(string dataJson, long revision, double offset)
    {
        // The bundled template encodes all meeting content as JSON and inserts it as text.
        var html = ApprovedMinutesTemplate.RenderHtml(dataJson);
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var scriptOpen = $"<script nonce=\"{nonce}\">";
        var wheelAndPosition = $$"""
            {{scriptOpen}}
            (() => {
              const revision = {{revision.ToString(CultureInfo.InvariantCulture)}};
              const report = ready => window.chrome.webview.postMessage({ revision, y: window.scrollY, ready });
              if (!document.getElementById("title").textContent) return;
              history.scrollRestoration = "manual";
              window.scrollTo(0, {{offset.ToString("R", CultureInfo.InvariantCulture)}});
              report(true);
              window.addEventListener("scroll", () => report(false), { passive: true });
              window.addEventListener("wheel", event => {
                if (event.ctrlKey || event.shiftKey || Math.abs(event.deltaY) <= Math.abs(event.deltaX)) return;
                event.preventDefault();
                const unit = event.deltaMode === 1 ? 28 : event.deltaMode === 2 ? window.innerHeight : 2.5;
                window.scrollBy(0, event.deltaY * unit);
              }, { passive: false });
            })();
            </script>
            """;
        return (html.Replace("<script>", scriptOpen, StringComparison.Ordinal)
                    .Replace("</head>", ReadingStyle + "</head>", StringComparison.Ordinal)
                    .Replace("</body>", wheelAndPosition + "</body>", StringComparison.Ordinal),
                $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'");
    }

    private const string ReadingStyle = """
        <style>
        @media screen {
          :root { --blue: #1A6FE0; --gray: #596575; --rule: #dce3eb; }
          body { font: 16px/1.75 "Segoe UI", "Microsoft YaHei UI", sans-serif; }
          main { max-width: 980px; padding: 24px clamp(16px, 4vw, 42px) 34px; }
          header { padding: 0 0 16px; border-bottom: 1px solid var(--rule); }
          h1, h2, .meta { top: auto; }
          h1 { font-size: clamp(23px, 4vw, 31px); line-height: 1.35; font-weight: 600; }
          .meta { margin-top: 7px; min-height: 0; font-size: 14px; line-height: 1.5; }
          nav, .feedback, .meta.blank { display: none; }
          section:first-of-type, section+section { margin-top: 25px; }
          section+section { border-top: 1px solid var(--rule); padding-top: 17px; }
          h2 { font-size: 20px; line-height: 1.5; font-weight: 600; margin-bottom: 8px; }
          .lead { margin-bottom: 12px; }
          .board { min-height: 0; padding: 14px clamp(12px, 3vw, 20px); background: #fbfcfe; font-size: 15px; line-height: 1.6; }
          .board h3 { font-size: 18px; line-height: 1.5; }
          .board h4 { font-size: 15px; line-height: 1.5; margin-top: 13px; }
          .digest { min-height: 0; padding: 8px; flex-wrap: wrap; }
          .mini { padding-left: 20px; }
          .cards { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(190px, 100%), 1fr)); gap: 8px; }
          .card { min-height: 0; }
          .card h5, .board table { font-size: 14px; line-height: 1.5; }
          .card .inside { padding: 8px; }
          .stamp { font-size: 11px; line-height: 1.5; color: var(--gray); }
          .flow { margin: 12px 0; }
          .flowchart { padding: 6px 0 0; min-height: 0; font-size: 14px; line-height: 1.5; }
          .steps { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(148px, 100%), 1fr)); gap: 8px; }
          .steps:before { display: none; }
          .num { width: 21px; height: 21px; font-size: 12px; }
          .stage { margin: 5px 0 0; }
          .stage>b, .flow-note, .flow figcaption { font-size: 14px; }
          .quote+.quote { margin-top: 18px; }
          .foot { margin-top: 20px; }
        }
        </style>
        """;
}
