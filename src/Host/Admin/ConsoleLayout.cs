namespace Emenda.Host.Admin;

internal static class ConsoleLayout
{
    public const string MediaType = "text/html; charset=utf-8";

    public static string Header(string current) => $$"""
<a class="skip" href="#main-content">跳到主要内容</a>
<header class="topbar">
  <a class="brand" href="/admin"><i class="mark" aria-hidden="true"></i>Emenda</a>
  <span class="product">管理工作台</span>
  <nav aria-label="管理导航">
    {{Nav("/admin", "上传任务", "M3 7h7l2 2h9v10H3z M3 7V5h7l2 2h7v2", current)}}
    {{Nav("/admin/mistakes", "错题台账", "M4 4h12a3 3 0 0 1 3 3v13H7a3 3 0 0 1-3-3z M4 16h15 M8 8h7 M8 11h4", current)}}
    {{Nav("/admin/extractions", "试卷分析", "M4 4h11 M4 4v16h15v-8 M9 15l1-4 8-8 3 3-8 8z", current)}}
    {{Nav("/admin/callers", "调用方凭据", "M14 4a5 5 0 1 1-3 9l-6 6H2v-3l7-7a5 5 0 0 1 5-5z M16 7h.01", current)}}
  </nav>
  <span id="who"></span>
  <button id="logout" hidden type="button">退出登录</button>
</header>
""";

    private static string Nav(string path, string label, string icon, string current) => $"""
        <a href="{path}" aria-current="{(path == current ? "page" : "false")}"><svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.65" stroke-linejoin="round" stroke-linecap="round"><path d="{icon}"/></svg>{label}</a>
        """;

    internal static string Asset(string name)
    {
        using var stream = typeof(ConsoleLayout).Assembly.GetManifestResourceStream($"Emenda.Host.Admin.Assets.{name}")
            ?? throw new InvalidOperationException($"Missing console asset {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static readonly string StudentPicker = Asset("student-picker.html");
    public static readonly string ImagePreview = Asset("image-preview.html");
    public static readonly string Styles = Asset("console.css");
}
