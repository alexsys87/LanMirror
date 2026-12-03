using System.Globalization;
using System.Net;
using System.Text;
using LanMirror.Core.Services;
using LanMirror.Core.Vfs;

namespace LanMirror.Core.Http;

/// <summary>Builds the mirror-style "Index of /path" page (light/dark aware, sortable, filterable).</summary>
internal static class ListingPage
{
    private const string Css = """
        :root{--bg:#fafafa;--fg:#1b1b1b;--muted:#6b6b6b;--line:#e6e6e6;--hover:#f0f4fa;--link:#0a5fb4;--card:#fff;--accent:#0067c0}
        @media (prefers-color-scheme:dark){:root{--bg:#1c1c1c;--fg:#e8e8e8;--muted:#9a9a9a;--line:#333;--hover:#262b33;--link:#6cb4ff;--card:#232323;--accent:#4cc2ff}}
        *{box-sizing:border-box}
        body{margin:0;background:var(--bg);color:var(--fg);font:14px/1.45 "Segoe UI Variable","Segoe UI",system-ui,-apple-system,Roboto,Ubuntu,sans-serif}
        header{padding:22px 28px 10px}
        h1{font-weight:600;font-size:22px;margin:0 0 6px;word-break:break-all}
        nav.crumbs{font-size:13px;color:var(--muted)} nav.crumbs a{color:var(--link);text-decoration:none} nav.crumbs a:hover{text-decoration:underline}
        main{padding:0 28px 28px}
        .bar{display:flex;gap:12px;align-items:center;flex-wrap:wrap;margin:10px 0 12px}
        .bar input{flex:0 1 320px;padding:7px 10px;border:1px solid var(--line);border-radius:6px;background:var(--card);color:var(--fg);font:inherit}
        .bar a.btn{padding:6px 12px;border-radius:6px;background:var(--accent);color:#fff;text-decoration:none;font-weight:500}
        @media (prefers-color-scheme:dark){.bar a.btn{color:#000}}
        .bar .info{color:var(--muted);font-size:13px;margin-left:auto}
        table{width:100%;border-collapse:collapse;background:var(--card);border:1px solid var(--line);border-radius:8px;overflow:hidden}
        th,td{padding:7px 12px;text-align:left;border-bottom:1px solid var(--line);white-space:nowrap}
        th{font-weight:600;font-size:13px;color:var(--muted)} th a{color:inherit;text-decoration:none} th a:hover{color:var(--link)}
        td.n{white-space:normal;word-break:break-all;width:100%} td.s,th.s{text-align:right;font-variant-numeric:tabular-nums} td.m{font-variant-numeric:tabular-nums;color:var(--muted)}
        tr:last-child td{border-bottom:0} tbody tr:hover{background:var(--hover)}
        a.e{color:var(--link);text-decoration:none} a.e:hover{text-decoration:underline}
        .ic{display:inline-block;width:18px;margin-right:8px;text-align:center}
        .empty{padding:24px;color:var(--muted);text-align:center}
        footer{padding:0 28px 24px;color:var(--muted);font-size:12px}
        form.up{display:contents} form.up input[type=file]{display:none}
        .bar label.btn,.bar button.btn{padding:6px 12px;border-radius:6px;border:1px solid var(--accent);background:transparent;color:var(--accent);font:inherit;font-weight:500;cursor:pointer}
        .bar .st{color:var(--muted);font-size:13px} .bar .st.err{color:#c42b1c}
        body.drag main{outline:2px dashed var(--accent);outline-offset:-6px;border-radius:8px}
        #dz{display:none;position:fixed;inset:auto 0 0 0;padding:14px;text-align:center;background:var(--accent);color:#fff;font-weight:500}
        @media (prefers-color-scheme:dark){#dz{color:#000}} body.drag #dz{display:block}
        @media (max-width:640px){td.m,th.m{display:none} header,main,footer{padding-left:12px;padding-right:12px}}
        """;

    private const string Script = """
        <script>
        (function(){var f=document.getElementById('f');if(!f)return;var rows=[].slice.call(document.querySelectorAll('tbody tr.r'));
        f.addEventListener('input',function(){var q=f.value.toLowerCase();rows.forEach(function(r){r.style.display=r.getAttribute('data-n').indexOf(q)>=0?'':'none';});});
        document.addEventListener('keydown',function(e){if(e.key==='/'&&document.activeElement!==f){e.preventDefault();f.focus();}});})();
        </script>
        """;

    /// <param name="uploadLimit">null: no upload form; 0: upload without a size limit; otherwise the largest file in bytes.</param>
    public static string Render(VfsItem dir, List<VfsItem> items, string sortColumn, bool descending, bool allowZip, long? uploadLimit, string serverName)
    {
        string path = dir.VirtualPath.EndsWith('/') ? dir.VirtualPath : dir.VirtualPath + "/";
        var sb = new StringBuilder(8192 + items.Count * 256);
        var culture = WebText.Culture;

        sb.Append("<!DOCTYPE html><html lang=\"").Append(WebText.Language).Append("\"><head><meta charset=\"utf-8\">")
          .Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
          .Append("<title>").Append(Enc(WebText.T("IndexOf") + " " + path)).Append(" — ").Append(Enc(serverName)).Append("</title>")
          .Append("<style>").Append(Css).Append("</style></head><body>");

        // Header + breadcrumbs
        sb.Append("<header><h1>").Append(Enc(WebText.T("IndexOf"))).Append(' ').Append(Enc(path)).Append("</h1><nav class=\"crumbs\">");
        sb.Append("<a href=\"/\">").Append(Enc(serverName)).Append("</a>");
        var segs = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var acc = new StringBuilder("/");
        foreach (var s in segs)
        {
            acc.Append(Uri.EscapeDataString(s)).Append('/');
            sb.Append(" / <a href=\"").Append(Attr(acc.ToString())).Append("\">").Append(Enc(s)).Append("</a>");
        }
        sb.Append("</nav></header><main>");

        // Toolbar
        int dirs = items.Count(i => i.IsDirectory);
        int files = items.Count - dirs;
        long totalSize = items.Where(i => !i.IsDirectory).Sum(i => i.Length);
        sb.Append("<div class=\"bar\"><input id=\"f\" type=\"search\" placeholder=\"").Append(Attr(WebText.T("Filter"))).Append("\" autocomplete=\"off\">");
        if (allowZip && items.Count > 0)
            sb.Append("<a class=\"btn\" href=\"?zip\" rel=\"nofollow\">⬇ ").Append(Enc(WebText.T("Zip"))).Append("</a>");
        if (uploadLimit is { } limit)
        {
            // Works without JavaScript too (the <noscript> button posts the form); the script adds progress and drag & drop.
            sb.Append("<form class=\"up\" id=\"u\" method=\"post\" enctype=\"multipart/form-data\" data-max=\"").Append(limit).Append("\">")
              .Append("<label class=\"btn\" title=\"").Append(Attr(limit > 0 ? string.Format(WebText.T("UploadLimit"), WebText.FormatSize(limit)) : WebText.T("UploadDrop"))).Append("\">")
              .Append("<input id=\"uf\" type=\"file\" name=\"file\" multiple>⬆ ").Append(Enc(WebText.T("Upload"))).Append("</label>")
              .Append("<noscript><style>form.up input[type=file]{display:inline}</style><button class=\"btn\" type=\"submit\">")
              .Append(Enc(WebText.T("UploadSend"))).Append("</button></noscript>")
              .Append("<span id=\"us\" class=\"st\" role=\"status\"></span></form>");
        }
        sb.Append("<span class=\"info\">")
          .Append(Enc(string.Format(culture, WebText.T("Items"), dirs, files, WebText.FormatSize(totalSize))))
          .Append("</span></div>");

        // Table
        sb.Append("<table><thead><tr>");
        AppendHeader(sb, "N", WebText.T("Name"), sortColumn, descending, "");
        AppendHeader(sb, "M", WebText.T("Modified"), sortColumn, descending, "m");
        AppendHeader(sb, "S", WebText.T("Size"), sortColumn, descending, "s");
        sb.Append("</tr></thead><tbody>");

        if (!dir.IsRoot)
        {
            sb.Append("<tr><td class=\"n\"><span class=\"ic\">↩</span><a class=\"e\" href=\"../\">")
              .Append(Enc(WebText.T("Parent"))).Append("</a></td><td class=\"m\"></td><td class=\"s\">—</td></tr>");
        }

        foreach (var item in Sort(items, sortColumn, descending))
        {
            string href = Uri.EscapeDataString(item.Name) + (item.IsDirectory ? "/" : "");
            string display = item.Name + (item.IsDirectory ? "/" : "");
            sb.Append("<tr class=\"r\" data-n=\"").Append(Attr(item.Name.ToLowerInvariant())).Append("\"><td class=\"n\"><span class=\"ic\">")
              .Append(Icon(item)).Append("</span><a class=\"e\" href=\"").Append(Attr(href)).Append("\">")
              .Append(Enc(display)).Append("</a></td><td class=\"m\">");
            if (item.LastWriteTimeUtc > DateTime.UnixEpoch)
                sb.Append(item.LastWriteTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            sb.Append("</td><td class=\"s\"");
            if (!item.IsDirectory) sb.Append(" title=\"").Append(item.Length.ToString("N0", culture)).Append('"');
            sb.Append('>').Append(item.IsDirectory ? "—" : Enc(WebText.FormatSize(item.Length))).Append("</td></tr>");
        }

        sb.Append("</tbody></table>");
        if (items.Count == 0) sb.Append("<div class=\"empty\">").Append(Enc(WebText.T("Empty"))).Append("</div>");
        sb.Append("</main><footer>").Append(Enc(WebText.T("Powered"))).Append("</footer>").Append(Script);
        if (uploadLimit is not null)
        {
            var texts = new Dictionary<string, string>
            {
                ["drop"] = WebText.T("UploadDrop"),
                ["progress"] = WebText.T("Uploading"),
                ["failed"] = WebText.T("UploadFailed"),
                ["tooLarge"] = WebText.T("UploadTooLarge"),
                ["limit"] = uploadLimit > 0 ? WebText.FormatSize(uploadLimit.Value) : "",
            };
            // The JSON encoder escapes <, > and &, so the strings cannot close the script element.
            sb.Append("<div id=\"dz\">").Append(Enc(WebText.T("UploadDrop"))).Append("</div><script>var T=")
              .Append(System.Text.Json.JsonSerializer.Serialize(texts)).Append(';').Append(UploadScript).Append("</script>");
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private const string UploadScript = """
        (function(){var u=document.getElementById('u'),f=document.getElementById('uf'),st=document.getElementById('us'),busy=false,depth=0;
        function msg(t,err){st.textContent=t;st.className=err?'st err':'st';}
        function send(files){if(busy||!files||!files.length)return;var max=+u.getAttribute('data-max');
        for(var i=0;i<files.length;i++){if(max&&files[i].size>max){msg(T.tooLarge.replace('{0}',files[i].name).replace('{1}',T.limit),true);return;}}
        var fd=new FormData();for(var j=0;j<files.length;j++)fd.append('file',files[j],files[j].name);
        var x=new XMLHttpRequest();x.open('POST',location.pathname);x.setRequestHeader('Accept','application/json');busy=true;msg(T.progress.replace('{0}','0'));
        x.upload.onprogress=function(e){if(e.lengthComputable)msg(T.progress.replace('{0}',Math.floor(e.loaded*100/e.total)));};
        x.onload=function(){busy=false;if(x.status===201){location.reload();return;}var t=T.failed+' ('+x.status+')';
        try{t=T.failed+': '+JSON.parse(x.responseText).error;}catch(e){}msg(t,true);f.value='';};
        x.onerror=function(){busy=false;msg(T.failed,true);f.value='';};x.send(fd);}
        f.addEventListener('change',function(){send(f.files);});
        u.addEventListener('submit',function(e){e.preventDefault();send(f.files);});
        function has(e){return e.dataTransfer&&[].indexOf.call(e.dataTransfer.types,'Files')>=0;}
        document.addEventListener('dragenter',function(e){if(!has(e))return;depth++;document.body.className='drag';});
        document.addEventListener('dragleave',function(e){if(!has(e))return;if(--depth<=0){depth=0;document.body.className='';}});
        document.addEventListener('dragover',function(e){if(has(e))e.preventDefault();});
        document.addEventListener('drop',function(e){if(!has(e))return;e.preventDefault();depth=0;document.body.className='';send(e.dataTransfer.files);});})();
        """;

    public static string ErrorPage(int status, string title, string text, string serverName)
    {
        return $$"""
            <!DOCTYPE html><html lang="{{WebText.Language}}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>{{status}} {{Enc(title)}}</title><style>{{Css}} .err{padding:60px 28px} .err b{font-size:56px;font-weight:600;color:var(--muted)}</style></head>
            <body><div class="err"><b>{{status}}</b><h1>{{Enc(title)}}</h1><p>{{Enc(text)}}</p><p><a class="e" href="/">← {{Enc(WebText.T("Home"))}}</a></p></div>
            <footer>{{Enc(serverName)}}</footer></body></html>
            """;
    }

    public static IEnumerable<VfsItem> Sort(IEnumerable<VfsItem> items, string column, bool descending)
    {
        var dirsFirst = items.OrderBy(i => i.IsDirectory ? 0 : 1);
        IOrderedEnumerable<VfsItem> ordered = column switch
        {
            "M" => descending ? dirsFirst.ThenByDescending(i => i.LastWriteTimeUtc) : dirsFirst.ThenBy(i => i.LastWriteTimeUtc),
            "S" => descending ? dirsFirst.ThenByDescending(i => i.Length) : dirsFirst.ThenBy(i => i.Length),
            _ => descending ? dirsFirst.ThenByDescending(i => i.Name, NaturalComparer.Instance) : dirsFirst.ThenBy(i => i.Name, NaturalComparer.Instance),
        };
        return column is "M" or "S" ? ordered.ThenBy(i => i.Name, NaturalComparer.Instance) : ordered;
    }

    private static void AppendHeader(StringBuilder sb, string col, string title, string current, bool desc, string cls)
    {
        bool active = current == col;
        string order = active && !desc ? "D" : "A";
        string arrow = active ? (desc ? " ▾" : " ▴") : "";
        sb.Append("<th").Append(cls.Length > 0 ? $" class=\"{cls}\"" : "").Append("><a href=\"?C=").Append(col).Append("&amp;O=").Append(order).Append("\">")
          .Append(Enc(title)).Append(arrow).Append("</a></th>");
    }

    private static string Icon(VfsItem item)
    {
        if (item.IsDirectory) return "📁";
        string ext = Path.GetExtension(item.Name).ToLowerInvariant();
        return ext switch
        {
            ".iso" or ".img" or ".vhd" or ".vhdx" or ".vmdk" or ".qcow2" => "💿",
            ".zip" or ".7z" or ".rar" or ".gz" or ".xz" or ".bz2" or ".zst" or ".tar" or ".tgz" or ".cab" => "🗜",
            ".deb" or ".rpm" or ".apk" or ".msi" or ".exe" or ".appimage" or ".pkg" or ".dmg" or ".msix" or ".flatpak" or ".snap" => "📦",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" => "🎬",
            ".mp3" or ".flac" or ".ogg" or ".wav" or ".m4a" => "🎵",
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".svg" => "🖼",
            ".pdf" or ".doc" or ".docx" or ".odt" or ".txt" or ".md" or ".rtf" => "📄",
            ".sig" or ".asc" or ".gpg" or ".sha256" or ".sha512" or ".md5" or ".sha1" => "🔑",
            _ => "📄",
        };
    }

    private static string Enc(string s) => WebUtility.HtmlEncode(s);
    private static string Attr(string s) => WebUtility.HtmlEncode(s);
}

/// <summary>Case-insensitive "natural" comparer: file2 &lt; file10.</summary>
internal sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
            {
                int si = i, sj = j;
                while (si < x.Length && x[si] == '0') si++;
                while (sj < y.Length && y[sj] == '0') sj++;
                int ei = si, ej = sj;
                while (ei < x.Length && char.IsDigit(x[ei])) ei++;
                while (ej < y.Length && char.IsDigit(y[ej])) ej++;
                int lenCmp = (ei - si).CompareTo(ej - sj);
                if (lenCmp != 0) return lenCmp;
                int c = string.CompareOrdinal(x, si, y, sj, ei - si);
                if (c != 0) return c;
                i = ei;
                j = ej;
            }
            else
            {
                int c = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
                if (c != 0) return c;
                i++;
                j++;
            }
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}
