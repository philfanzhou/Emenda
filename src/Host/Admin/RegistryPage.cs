namespace Emenda.Host.Admin;

internal static class RegistryPage
{
    private static readonly string Script = ConsoleLayout.Asset("registry.js");

    public static IResult Render(HttpContext http, bool mistakes)
    {
        var title = mistakes ? "错题台账" : "上传任务";
        var path = mistakes ? "/admin/mistakes" : "/admin";
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Text($$"""
<!DOCTYPE html>
<html lang="zh-CN"><head>
<meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta name="referrer" content="same-origin"><title>{{title}} · Emenda 管理控制台</title>
<style>{{ConsoleLayout.Styles}}</style></head>
<body data-registry="{{(mistakes ? "mistakes" : "jobs")}}">
{{ConsoleLayout.Header(path)}}
<main id="main-content">
  <div class="breadcrumb">管理工作台 <span aria-hidden="true">/</span> {{title}}</div>
  <header class="banner"><div class="banner-copy"><h1>{{title}}</h1>
    <p>{{(mistakes ? "按学生查阅错题，核对题图、作答与审核结果。" : "追踪试卷从上传到入库的进度，查看原图与判题结果。")}}</p></div>
    <div class="banner-art" aria-hidden="true"><i class="sheet"></i><i class="sheet front"></i></div>
  </header>
  <div id="notice" class="notice" role="status" hidden></div>
  <section id="login" class="panel registry-login" hidden><div><h2>管理员登录</h2><p id="login-help">使用统一身份账户进入工作台。</p></div>
    <a id="signin" class="button primary" href="/admin/auth/oidc/start">使用 OIDC 登录 →</a></section>
  <section id="registry" class="panel registry" aria-label="{{title}}" hidden>
    <div class="registry-head"><h2>{{(mistakes ? "错题列表" : "任务列表")}}</h2><time id="today"></time></div>
    <form id="filters" class="searchbar"><input type="search" id="student" aria-label="学生 ID" placeholder="输入学生 ID 精确查找" maxlength="36" autocomplete="off">
      <button class="primary" type="submit">查询</button><button id="clear" class="clear" type="button" hidden>清除筛选</button></form>
    <div class="registry-scroll"><table><thead><tr>{{(mistakes
        ? "<th>题目 / 编号</th><th>学生 ID</th><th>审核状态</th><th>入库时间</th>"
        : "<th>学生 / 任务编号</th><th>调用方</th><th>处理状态</th><th>错题 / 已确认</th><th>上传时间</th>")}}<th>操作</th></tr></thead>
      <tbody id="rows"></tbody></table></div>
    <div id="state" class="registry-state" role="status">正在读取…</div>
    <footer class="registry-foot"><span id="count"></span><div class="row"><button id="prev" disabled>上一页</button><span id="page"></span><button id="next" disabled>下一页</button></div></footer>
  </section>
  <dialog id="detail" class="registry-dialog" aria-labelledby="detail-title">
    <header class="dialog-head"><h2 id="detail-title">错题详情</h2><button data-close aria-label="关闭错题详情">关闭</button></header>
    <div id="detail-body" class="dialog-body"></div><footer class="dialog-foot"><button id="detail-delete" class="danger" hidden>删除错题</button></footer>
  </dialog>
  <dialog id="confirm" class="registry-dialog" aria-labelledby="delete-title"><header class="dialog-head"><h2 id="delete-title"></h2></header>
    <div class="dialog-body"><p id="delete-target"></p><p id="delete-help" class="muted"></p><p id="delete-error" class="notice error" hidden role="alert"></p></div>
    <footer class="dialog-foot"><button data-close autofocus>取消</button><button id="commit" class="destructive">确认删除</button></footer>
  </dialog>
</main><script>{{Script}}</script></body></html>
""", ConsoleLayout.MediaType);
    }
}
