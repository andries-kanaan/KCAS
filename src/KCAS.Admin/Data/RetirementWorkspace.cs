using System.Security.Cryptography;
using System.Text;
using KCAS.Admin.Security;

namespace KCAS.Admin.Data;

internal static class RetirementWorkspace
{
    public const string Version = "1.0.4";
    private static readonly Lazy<string> Template = new(Build);

    public static void MapRetirementWorkspace(this WebApplication app)
    {
        app.MapGet("/retirement/workspace", (HttpContext context) =>
        {
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy =
                $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'; img-src data: blob:; " +
                "frame-ancestors 'self'; base-uri 'none'; form-action 'none'; sandbox allow-scripts allow-downloads allow-modals";
            return Results.Content(Template.Value.Replace("__NONCE__", nonce), "text/html; charset=utf-8");
        }).RequireAuthorization(KcasPermissions.AdvicePrepare);
    }

    private static Stream Asset(string file) => typeof(RetirementWorkspace).Assembly
        .GetManifestResourceStream($"KCAS.Admin.Retirement.V104.{file}")
        ?? throw new InvalidOperationException($"Missing optimiser asset: {file}");

    private static string Read(string file)
    {
        using var reader = new StreamReader(Asset(file));
        return reader.ReadToEnd();
    }

    internal static string Build() => Render(false);
    internal static string BuildClient() => Render(true);

    private static string Render(bool offline)
    {
        using var logo = Asset("logo.jpg");
        using var data = new MemoryStream();
        logo.CopyTo(data);
        var scripts = new List<string>
        {
            (offline ? "var RTO_CTX={kind:'client',access:'client'}, RTO_MODE='client';" : "var RTO_CTX={kind:'kcas',access:'adviser'};")
                + $"var RTO_VERSION='{Version}';"
        };
        foreach (var file in new[] { "taxyears", "cases", "engine", "tests", "i18n", "i18n_af", "ui", "report", "kcas", "client-file" })
        {
            if (offline && file is "kcas" or "tests") continue;
            scripts.Add(Read(file + ".js").ReplaceLineEndings("\n"));
        }
        // A client file has no KCAS connection. Allow only the embedded, versioned scripts.
        var hashes = string.Join(" ", scripts.Select(s => "'sha256-" +
            Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(s))) + "'"));
        var policy = offline
            ? $"<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src {hashes}; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'\">"
            : "";
        var payload = offline ? "<script type=\"application/json\" id=\"lockedPlan\">__PLAN_CIPHERTEXT__</script>"
            : $"<script type=\"application/octet-stream\" id=\"clientTemplate\">{Convert.ToBase64String(Encoding.UTF8.GetBytes(BuildClient()))}</script>";
        var menu = offline ? "" : """
            <div class="more"><button class="btn small" data-act="moreMenu" data-t="tbMore">More</button>
              <div class="menu" id="moreMenu">
                <a data-act="excel" data-t="tbExcel">Excel workings</a>
                <a data-act="outcome" data-t="tbOutcome">Outcome file</a>
              </div>
            </div>
            """;
        var confirm = offline ? "" : """
            <label><span id="confirmCaption">Confirm passphrase</span><input required id="planConfirm" type="password" autocomplete="new-password"></label>
            <button type="button" id="planCancel" class="btn">Cancel</button>
            """;
        var scriptTag = offline ? "<script>" : "<script nonce=\"__NONCE__\">";
        return $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8">
            {{policy}}
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Retirement Tax Optimiser</title>
            <style>{{Read("style.css")}}</style><style id="pageLang"></style>
            <style>
              #compactNav { display:none; }
              #planDialog { border:0; border-radius:6px; padding:24px; max-width:min(420px,90vw); color:var(--ink); }
              #planDialog::backdrop { background:rgb(21 15 32 / 50%); }
              #planDialog input { display:block; width:100%; padding:9px; margin:5px 0 14px; }
              #planError { color:var(--bad); }
              @media screen {
                .topbar { flex-wrap:wrap; gap:8px; }
                .topbar .title { min-width:180px; }
                nav.side .grp { letter-spacing:0; }
                main { overflow-x:auto; }
                .card { overflow-x:auto; }
              }
              @media screen and (max-width:900px) {
                #compactNav { display:block; width:100%; padding:7px; color:var(--aub); }
                .topbar { padding:8px; }
                .topbar .title, .topbar .prepared { display:none; }
                .topbar img.logo { height:32px; margin-right:auto; }
                .topbar .more { position:static; }
                .topbar .menu { right:4px; top:98%; min-width:min(290px,95vw); }
                main { padding:12px; }
                .grid { grid-template-columns:1fr; }
              }
            </style>
            </head><body>
            <dialog id="planDialog" aria-labelledby="planHeading">
              <div id="planForm">
                <h2 id="planHeading">Kanaan | Retirement plan</h2>
                <p id="planHint">Enter the passphrase. / Voer die wagwoord in.</p>
                <p id="planError" role="alert"></p>
                <label><span id="passCaption">Passphrase / Wagwoord</span><input required id="planPass" type="password" autocomplete="off"></label>
                {{confirm}}
                <button id="planSubmit" type="button" class="btn gold">Open / Maak oop</button>
              </div>
            </dialog>
            <div id="clientApp" {{(offline ? "hidden" : "")}}>
            <div class="topbar">
              <img class="logo" alt="Kanaan Asset Managers" src="data:image/jpeg;base64,{{Convert.ToBase64String(data.ToArray())}}">
              <div class="title"><span data-t="appTitle"></span><small data-t="appSub"></small></div>
              <span class="prepared" id="preparedFor"></span>
              <button class="btn small gold" data-act="print" data-t="tbPrint">Print report</button>
              <button class="btn small" id="clientFile" type="button">Save for client</button>
              {{menu}}
              <div class="lang"><button data-lang="en">EN</button><button data-lang="af">AF</button></div>
              <select id="compactNav" aria-label="Optimiser section"></select>
            </div>
            <div class="layout"><nav class="side" id="nav"></nav><main id="main"></main></div>
            <input type="file" hidden id="fileOpen">
            </div>
            <div class="busy" id="busy" data-t="recalcing"></div><div id="report"></div>
            {{payload}}
            {{string.Join("\n", scripts.Select(s => scriptTag + s + "</script>"))}}
            </body></html>
            """;
    }
}
