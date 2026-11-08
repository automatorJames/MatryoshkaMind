using System.Text.Json;
using MatryoshkaMind.Core;
using MatryoshkaMind.Data;

namespace MatryoshkaMind.Components.Chat;

/// <summary>Shared state and actions for everything rendered inside the chat page.</summary>
public sealed class ChatContext
{
    public required SessionGraph Graph { get; set; }
    public required Engine Engine { get; init; }
    public required Func<AppSettings> Settings { get; init; }
    public required Func<Anchor, Task> Zoom { get; init; }
    public required Func<Anchor, Task> Reveal { get; init; }
    public required Func<Task> Refresh { get; init; }
    public required Func<string, Task> Toast { get; init; }

    public Guid? ZoomAnchorId { get; set; }

    /// <summary>Anchors serialized for the client-side highlighter.</summary>
    public string AnchorsJson(IReadOnlyList<Anchor> anchors) =>
        JsonSerializer.Serialize(anchors.Select(a => new
        {
            id = a.Id,
            sb = a.StartBlock,
            so = a.StartOffset,
            eb = a.EndBlock,
            eo = a.EndOffset,
            d = Graph.DepthOf(a),
            c = a.Collapsed,
            u = a.Understood,
        }));

    public string IllustrationDoc(string frameId, string content) => BuildIllustrationDoc(frameId, content, Settings().Theme);

    public static string BuildIllustrationDoc(string frameId, string content, ThemePalette theme) => $$"""
        <!doctype html><html><head><meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data: blob:; font-src data:">
        <style>
        :root{color-scheme:dark}
        html,body{margin:0;background:transparent;color:#f3e6d8;font:15px/1.5 "Instrument Sans",system-ui,-apple-system,"Segoe UI",sans-serif}
        html{overflow:hidden}
        body{padding:14px 16px;overflow-x:auto;display:flow-root}
        svg{max-width:100%;height:auto}
        text{fill:#f3e6d8}
        {{theme.IllustrationCss()}}
        </style></head><body>
        {{content}}
        <script>(function(){var id="{{frameId}}";function post(){var b=document.body,h=b.scrollHeight;for(var i=0;i<b.children.length;i++){var r=b.children[i].getBoundingClientRect();h=Math.max(h,r.bottom+window.scrollY+16)}parent.postMessage({mmFrame:id,h:Math.ceil(h)},"*")}try{new ResizeObserver(post).observe(document.body)}catch(e){}window.addEventListener("load",post);setTimeout(post,50);setTimeout(post,400);post()})();</script>
        </body></html>
        """;
}
