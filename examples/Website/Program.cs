// A minimal self-contained site. The supervisor assigns the private URL and persistent directory.
var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var folder = Environment.GetEnvironmentVariable("RM_SITE_DATA") ?? Path.Combine(app.Environment.ContentRootPath, "data");
Directory.CreateDirectory(folder);
var counter = Path.Combine(folder, "visits.txt");
var visits = File.Exists(counter) && long.TryParse(File.ReadAllText(counter), out var saved) ? saved : 0L;
var gate = new object();
app.MapGet("/health/ready", () => Results.Ok(new { status = "ready" }));
app.MapGet("/api/visits", () =>
{
    lock (gate) return Results.Ok(new { visits });
});
app.MapPost("/api/visits", () =>
{
    lock (gate)
    {
        File.WriteAllText(counter + ".tmp", (visits + 1).ToString());
        File.Move(counter + ".tmp", counter, true);
        return Results.Ok(new { visits = ++visits });
    }
});
app.MapMethods("/", ["GET", "HEAD"], () => Results.Content("""
    <!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
    <title>工作站 · 访问记录</title>
    <style>
    body{min-height:100vh;margin:0;background:linear-gradient(125deg,#edf4fc,#f9fbff);display:grid;place-content:center;color:#172f52;font:16px system-ui}
    main{padding:36px;min-width:15rem;background:linear-gradient(150deg,white,#f6faff);border:1px solid #d5e2f5;border-radius:22px;box-shadow:0 12px 48px #19386710}
    h1{font-size:20px;margin:0}output{display:block;font-size:56px;font-weight:700;margin:18px 0}
    button{font:inherit;color:white;background:linear-gradient(100deg,#226add,#1f55bd);padding:10px 22px;border:0;border-radius:10px;cursor:pointer}
    button:hover{filter:brightness(1.09)}button:active{transform:translateY(1px)}button:disabled{opacity:.55}
    </style><main><h1>工作站访问记录</h1><output>…</output><button>记录一次访问</button></main>
    <script>
    const action=document.querySelector('button'), count=document.querySelector('output')
    async function visits(method){
      action.disabled=true
      try{const r=await fetch('/api/visits',{method});if(!r.ok) throw Error();count.textContent=(await r.json()).visits}
      catch{count.textContent='服务不可用'}finally{action.disabled=false}
    }
    action.onclick=()=>visits('POST');visits('GET')
    </script></html>
    """, "text/html; charset=utf-8"));
app.Run();
