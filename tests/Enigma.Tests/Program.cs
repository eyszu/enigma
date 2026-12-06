using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Enigma;

int passed = 0, failed = 0;
void Check(string name, bool ok, string? detail = null)
{
    if (ok) { passed++; Console.WriteLine($"  ok   {name}"); }
    else { failed++; Console.WriteLine($"  FAIL {name} {detail}"); }
}

var uploadDir = Path.Combine(Path.GetTempPath(), "enigma-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(uploadDir);

var app = new EnigmaApp(new EnigmaOptions { Reactors = 2, Log = false, Development = true });
var order = new List<string>();

// ---- middleware & routes -------------------------------------------------------------------------------
app.Use(async (req, res, next) =>
{
    if (req.Path == "/mw") order.Add("a-before");
    await next();
    if (req.Path == "/mw") order.Add("a-after");
});
app.Use("/mw", async (req, res, next) =>
{
    order.Add("b-before");
    await Task.Delay(5);
    await next();
    order.Add("b-after");
});
app.Get("/", (req, res) => res.Send("Hello, World!"));
app.Get("/mw", (req, res) => { order.Add("handler"); return res.Send("mw"); });
app.Get("/user/:id", (req, res) => res.Send("user " + req.Param("id")));
app.Get("/num/:n", (req, res) => res.Json(new { n = req.Param<int>("n") * 2 }));
app.Get("/files/*path", (req, res) => res.Send("file " + req.Param("path")));
app.Get("/q", (req, res) => res.Send($"{req.Query("a")}|{req.Query<int>("b", 7)}|{req.Query("c")}"));
app.Get("/async", async (req, res) => { await Task.Delay(30); await res.Json(new { ok = true, t = Environment.CurrentManagedThreadId > 0 }); });
app.Get("/guard", (req, res, next) => req.Header("x-key") == "k" ? next() : res.Status(401).Send("nope"), (req, res) => res.Send("in"));
app.Post("/echo", (req, res) => res.Send(req.Body));
app.Post("/json", (req, res) =>
{
    var p = req.Json<Person>();
    return res.Status(201).Json(new { hello = p.Name, next = p.Age + 1 });
});
app.Post("/form", (req, res) =>
{
    var f = req.Form();
    return res.Json(new { a = f["a"], b = f.GetAll("b") });
});
app.Post("/upload", async (req, res) =>
{
    var form = req.Form();
    var infos = new List<object>();
    foreach (var file in form.Files)
    {
        await file.SaveToAsync(Path.Combine(uploadDir, file.SafeFileName));
        infos.Add(new { file.Name, file.FileName, file.SafeFileName, file.ContentType, file.Length, sha = Convert.ToHexString(SHA256.HashData(file.Data.Span)) });
    }
    await res.Json(new { fields = form.Fields.ToDictionary(f => f.Name, f => f.Value), files = infos });
}).MaxBody(64 * 1024 * 1024);
app.Get("/boom", (req, res) => throw new InvalidOperationException("kaboom"));
app.Get("/boom-async", async (req, res) => { await Task.Delay(5); throw new InvalidOperationException("async kaboom"); });
app.Get("/http404", (req, res) => throw new HttpException(404, "no such widget"));
app.Get("/twice", (req, res) => { res.Send("one"); return res.Send("two"); });
app.Get("/nexttwice", async (req, res, next) => { await next(); await next(); }, (req, res) => res.Send("x"));
app.Get("/inject", (req, res) => res.Header("X-A", "b\r\nSet-Cookie: pwn=1").Send("x"));
app.Get("/silent", (req, res) => default);
app.Post("/small", (req, res) => res.Send("ok"));
app.Group("/api", api =>
{
    api.Use((req, res, next) => { res.Header("X-Api", "1"); return next(); });
    api.Get("/ping", (req, res) => res.Send("pong"));
    api.Get("/items/:id", (req, res) => res.Send("item " + req.Param("id")));
});
app.Get("/outside", (req, res) => res.Send(res.GetHeader("X-Api") ?? "none"));

int port = app.Start(0);
string baseUrl = $"http://127.0.0.1:{port}";
using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

Console.WriteLine("basics");
Check("hello", await http.GetStringAsync("/") == "Hello, World!");
Check("route param", await http.GetStringAsync("/user/42") == "user 42");
Check("percent-decoded param", await http.GetStringAsync("/user/a%20b") == "user a b");
Check("typed param", await http.GetStringAsync("/num/21") == "{\"n\":42}");
Check("wildcard", await http.GetStringAsync("/files/a/b/c.txt") == "file a/b/c.txt");
Check("query", await http.GetStringAsync("/q?a=x%20y&b=5") == "x y|5|");
Check("trailing slash", await http.GetStringAsync("/user/1/") == "user 1");
{
    var r = await http.GetAsync("/nope");
    Check("404", r.StatusCode == HttpStatusCode.NotFound);
    Check("404 text", (await r.Content.ReadAsStringAsync()).StartsWith("Cannot GET /nope"));
    var r2 = await http.GetAsync("/usr/1");
    Check("404 did-you-mean", (await r2.Content.ReadAsStringAsync()).Contains("Did you mean: GET /user/:id"), await r2.Content.ReadAsStringAsync());
}
{
    var r = await http.PostAsync("/", new StringContent("x"));
    Check("405", r.StatusCode == HttpStatusCode.MethodNotAllowed);
    Check("405 Allow", r.Content.Headers.Allow.Contains("GET") && r.Content.Headers.Allow.Contains("HEAD"));
}
{
    var r = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/"));
    Check("HEAD via GET", r.StatusCode == HttpStatusCode.OK && r.Content.Headers.ContentLength == 13);
    var o = await http.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/user/1"));
    Check("auto OPTIONS", o.StatusCode == HttpStatusCode.NoContent && o.Content.Headers.Allow.Count > 0);
}

Console.WriteLine("middleware");
order.Clear();
await http.GetStringAsync("/mw");
Check("onion order", string.Join(",", order) == "a-before,b-before,handler,b-after,a-after", string.Join(",", order));
Check("route middleware blocks", (await http.GetAsync("/guard")).StatusCode == HttpStatusCode.Unauthorized);
{
    var m = new HttpRequestMessage(HttpMethod.Get, "/guard"); m.Headers.Add("x-key", "k");
    Check("route middleware passes", await (await http.SendAsync(m)).Content.ReadAsStringAsync() == "in");
}
{
    var r = await http.GetAsync("/api/ping");
    Check("group route + middleware", await r.Content.ReadAsStringAsync() == "pong" && r.Headers.Contains("X-Api"));
    Check("group param", await http.GetStringAsync("/api/items/9") == "item 9");
    Check("group middleware does not leak", await http.GetStringAsync("/outside") == "none");
}

Console.WriteLine("async");
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var tasks = Enumerable.Range(0, 100).Select(_ => http.GetStringAsync("/async")).ToArray();
    var results = await Task.WhenAll(tasks);
    Check("100 concurrent async handlers", results.All(x => x.StartsWith("{\"ok\":true")), results.FirstOrDefault());
    Check("async handlers overlap (not serialized)", sw.ElapsedMilliseconds < 1500, sw.ElapsedMilliseconds + "ms");
}

Console.WriteLine("json & forms");
{
    var r = await http.PostAsync("/json", new StringContent("{\"name\":\"Ada\",\"age\":36}", Encoding.UTF8, "application/json"));
    Check("json in/out", r.StatusCode == HttpStatusCode.Created && await r.Content.ReadAsStringAsync() == "{\"hello\":\"Ada\",\"next\":37}");
    var bad = await http.PostAsync("/json", new StringContent("{\"name\":", Encoding.UTF8, "application/json"));
    Check("bad json is 400", bad.StatusCode == HttpStatusCode.BadRequest);
    Check("bad json explains", (await bad.Content.ReadAsStringAsync()).Contains("Invalid JSON"), await bad.Content.ReadAsStringAsync());
    var form = await http.PostAsync("/form", new FormUrlEncodedContent([new("a", "x y"), new("b", "1"), new("b", "2")]));
    Check("urlencoded", await form.Content.ReadAsStringAsync() == "{\"a\":\"x y\",\"b\":[\"1\",\"2\"]}", await form.Content.ReadAsStringAsync());
}

Console.WriteLine("multipart");
{
    var big = new byte[3 * 1024 * 1024 + 17];
    RandomNumberGenerator.Fill(big);
    // make sure CRLF and boundary-like sequences are in the payload
    Encoding.ASCII.GetBytes("\r\n--not-the-boundary\r\n\r\n").CopyTo(big, 1000);
    var small = Encoding.UTF8.GetBytes("héllo wörld\r\nline2");
    using var mp = new MultipartFormDataContent("----EnigmaBoundary123");
    mp.Add(new StringContent("Ada Lovelace"), "name");
    mp.Add(new StringContent("multi\r\nline value"), "bio");
    var f1 = new ByteArrayContent(small); f1.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
    mp.Add(f1, "doc", "notes.txt");
    mp.Add(new ByteArrayContent(big), "blob", "../../evil name.bin");
    var r = await http.PostAsync("/upload", mp);
    string body = await r.Content.ReadAsStringAsync();
    Check("multipart 200", r.StatusCode == HttpStatusCode.OK, body);
    Check("fields parsed", body.Contains("\"name\":\"Ada Lovelace\"") && body.Contains("multi\\r\\nline value"), body);
    Check("text file saved intact", File.Exists(Path.Combine(uploadDir, "notes.txt")) && File.ReadAllBytes(Path.Combine(uploadDir, "notes.txt")).AsSpan().SequenceEqual(small));
    Check("traversal name sanitized", body.Contains("\"safeFileName\":\"evil name.bin\""), body);
    string savedBig = Path.Combine(uploadDir, "evil name.bin");
    Check("3MB binary intact", File.Exists(savedBig) && File.ReadAllBytes(savedBig).AsSpan().SequenceEqual(big));
    Check("content type kept", body.Contains("\"contentType\":\"text/plain\""));

    var noBoundary = new HttpRequestMessage(HttpMethod.Post, "/upload") { Content = new StringContent("x") };
    noBoundary.Content.Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data");
    var nb = await http.SendAsync(noBoundary);
    Check("missing boundary 400", nb.StatusCode == HttpStatusCode.BadRequest && (await nb.Content.ReadAsStringAsync()).Contains("boundary"), await nb.Content.ReadAsStringAsync());

    var trunc = new HttpRequestMessage(HttpMethod.Post, "/upload") { Content = new StringContent("--XX\r\nContent-Disposition: form-data; name=\"a\"\r\n\r\nvalue-never-closed") };
    trunc.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=XX");
    var tr = await http.SendAsync(trunc);
    Check("truncated multipart 400", tr.StatusCode == HttpStatusCode.BadRequest && (await tr.Content.ReadAsStringAsync()).Contains("never closed"), await tr.Content.ReadAsStringAsync());

    var quoted = new HttpRequestMessage(HttpMethod.Post, "/upload")
    {
        Content = new ByteArrayContent(Encoding.UTF8.GetBytes(
            "preamble\r\n--q\r\nContent-Disposition: form-data; name=\"we\\\"ird\"; filename*=UTF-8''na%C3%AFve.txt\r\n\r\nDATA\r\n--q--\r\nepilogue")),
    };
    quoted.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=\"q\"");
    var qr = await http.SendAsync(quoted);
    string qb = await qr.Content.ReadAsStringAsync();
    Check("quoted boundary, preamble, RFC5987 filename", qb.Contains("\"fileName\":\"na\\u00EFve.txt\"") || qb.Contains("naïve.txt"), qb);
}

Console.WriteLine("body framing");
{
    using var chunked = new HttpRequestMessage(HttpMethod.Post, "/echo") { Content = new PushStreamContent(async s => { await s.WriteAsync("hello "u8.ToArray()); await Task.Delay(10); await s.WriteAsync("chunked world"u8.ToArray()); }) };
    var r = await http.SendAsync(chunked);
    Check("chunked request body", r.StatusCode == HttpStatusCode.OK && await r.Content.ReadAsStringAsync() == "hello chunked world", await r.Content.ReadAsStringAsync());

    using var c100 = new HttpClient { BaseAddress = new Uri(baseUrl) };
    c100.DefaultRequestHeaders.ExpectContinue = true;
    var payload = new string('z', 200_000);
    var r2 = await c100.PostAsync("/echo", new StringContent(payload));
    Check("Expect: 100-continue", (await r2.Content.ReadAsStringAsync()).Length == 200_000);

    var r3 = await http.PostAsync("/small", new StringContent(new string('x', 9 * 1024 * 1024)));
    Check("413 over MaxBodySize", r3.StatusCode == HttpStatusCode.RequestEntityTooLarge, r3.StatusCode.ToString());
    Check("413 explains", (await r3.Content.ReadAsStringAsync()).Contains("MaxBody"), await r3.Content.ReadAsStringAsync());
}

Console.WriteLine("raw sockets");
{
    async Task<string> Raw(string request, int expectResponses, int timeoutMs = 3000)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        var s = tcp.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes(request));
        var sb = new StringBuilder();
        var buf = new byte[8192];
        var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            while (!cts.IsCancellationRequested)
            {
                int n = await s.ReadAsync(buf, cts.Token);
                if (n == 0) break;
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                if (System.Text.RegularExpressions.Regex.Matches(sb.ToString(), "HTTP/1\\.1 ").Count >= expectResponses && expectResponses > 0 && sb.ToString().TrimEnd().Length > 0 && Complete(sb.ToString(), expectResponses)) break;
            }
        }
        catch (OperationCanceledException) { }
        return sb.ToString();
    }
    bool Complete(string s, int n) => System.Text.RegularExpressions.Regex.Matches(s, "Content-Length: (\\d+)\\r\\n").Count >= n && (s.Split("HTTP/1.1 ").Skip(1).All(p => { var m = System.Text.RegularExpressions.Regex.Match(p, "Content-Length: (\\d+)\\r\\n.*?\\r\\n\\r\\n(.*)", System.Text.RegularExpressions.RegexOptions.Singleline); return m.Success && m.Groups[2].Length >= int.Parse(m.Groups[1].Value); }));

    string pipelined = string.Concat(Enumerable.Repeat("GET / HTTP/1.1\r\nHost: x\r\n\r\n", 5));
    string resp = await Raw(pipelined, 5);
    Check("5 pipelined requests, 5 responses", System.Text.RegularExpressions.Regex.Matches(resp, "Hello, World!").Count == 5, resp);

    string mixed = "GET /async HTTP/1.1\r\nHost: x\r\n\r\nGET /user/7 HTTP/1.1\r\nHost: x\r\n\r\n";
    string mr = await Raw(mixed, 2);
    int ia = mr.IndexOf("\"ok\":true"), iu = mr.IndexOf("user 7");
    Check("pipelined async then sync keep order", ia > 0 && iu > ia, mr);

    string closeResp = await Raw("GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n", 1);
    Check("Connection: close honoured", closeResp.Contains("Connection: close"));

    string http10 = await Raw("GET / HTTP/1.0\r\n\r\n", 1);
    Check("HTTP/1.0 works", http10.StartsWith("HTTP/1.1 200") && http10.Contains("Hello, World!"), http10);

    Check("garbage request line -> 400", (await Raw("BLAH\r\n\r\n", 1)).StartsWith("HTTP/1.1 400"));
    Check("unknown method -> 501", (await Raw("BREW / HTTP/1.1\r\nHost: x\r\n\r\n", 1)).StartsWith("HTTP/1.1 501"));
    Check("CL + TE smuggling -> 400", (await Raw("POST /echo HTTP/1.1\r\nHost: x\r\nContent-Length: 4\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n", 1)).StartsWith("HTTP/1.1 400"));
    Check("header with space before colon -> 400", (await Raw("GET / HTTP/1.1\r\nHost : x\r\n\r\n", 1)).StartsWith("HTTP/1.1 400"));
    string huge = "GET / HTTP/1.1\r\nHost: x\r\nX: " + new string('a', 20000) + "\r\n\r\n";
    Check("oversized headers -> 431", (await Raw(huge, 1)).StartsWith("HTTP/1.1 431"));

    // slow request: header split across packets
    using var slow = new TcpClient(); await slow.ConnectAsync("127.0.0.1", port);
    var ss = slow.GetStream();
    await ss.WriteAsync("GET /user/9 HT"u8.ToArray()); await Task.Delay(50);
    await ss.WriteAsync("TP/1.1\r\nHost: x\r\n\r"u8.ToArray()); await Task.Delay(50);
    await ss.WriteAsync("\n"u8.ToArray());
    var rb = new byte[512]; int rn = await ss.ReadAsync(rb);
    Check("request split across packets", Encoding.ASCII.GetString(rb, 0, rn).Contains("user 9"));
}

Console.WriteLine("errors (development)");
{
    var r = await http.GetAsync("/boom");
    string t = await r.Content.ReadAsStringAsync();
    Check("500", r.StatusCode == HttpStatusCode.InternalServerError);
    Check("text page names exception + message", t.Contains("InvalidOperationException: kaboom"));
    Check("text page points at this file and line", t.Contains("Program.cs:") && t.Contains("Thrown at"), t.Split('\n').Take(8).Aggregate((a, b) => a + "|" + b));
    Check("text page shows source snippet", t.Contains("kaboom\")"));
    Check("text page shows route registration", t.Contains("GET /boom registered at Program.cs:"));
    Check("text page shows pipeline", t.Contains("Pipeline") && t.Contains("handler at Program.cs"));

    var ar = await http.GetAsync("/boom-async");
    string at = await ar.Content.ReadAsStringAsync();
    Check("async exception caught", ar.StatusCode == HttpStatusCode.InternalServerError && at.Contains("async kaboom"));

    var jm = new HttpRequestMessage(HttpMethod.Get, "/boom"); jm.Headers.Accept.ParseAdd("application/json");
    string jt = await (await http.SendAsync(jm)).Content.ReadAsStringAsync();
    Check("json error", jt.Contains("\"type\":\"System.InvalidOperationException\"") && jt.Contains("\"location\""));
    var hm = new HttpRequestMessage(HttpMethod.Get, "/boom"); hm.Headers.Accept.ParseAdd("text/html");
    string ht = await (await http.SendAsync(hm)).Content.ReadAsStringAsync();
    Check("html error page", ht.Contains("<!doctype html>") && ht.Contains("kaboom") && ht.Contains("<mark>"));

    var h4 = await http.GetAsync("/http404");
    Check("HttpException status+message", h4.StatusCode == HttpStatusCode.NotFound && (await h4.Content.ReadAsStringAsync()).Contains("no such widget"));
    var tw = await http.GetAsync("/twice");
    Check("double send explained", tw.StatusCode == HttpStatusCode.InternalServerError && (await tw.Content.ReadAsStringAsync()).Contains("forgot to 'return'"));
    var nt = await http.GetAsync("/nexttwice");
    Check("next() twice explained", (await nt.Content.ReadAsStringAsync()).Contains("next() was called more than once"));
    var inj = await http.GetAsync("/inject");
    Check("header injection refused", inj.StatusCode == HttpStatusCode.InternalServerError && !inj.Headers.Contains("Set-Cookie") && (await inj.Content.ReadAsStringAsync()).Contains("inject"));
    var sl = await http.GetAsync("/silent");
    Check("no-response handler warns, does not hang", sl.StatusCode == HttpStatusCode.OK && sl.Headers.Contains("X-Enigma-Warning"));
    var pe = await http.GetAsync("/num/abc");
    Check("typed param failure is a clear 400", pe.StatusCode == HttpStatusCode.BadRequest && (await pe.Content.ReadAsStringAsync()).Contains("must be a valid Int32"));
    Check("connection survives a 500", await http.GetStringAsync("/") == "Hello, World!");
}

app.Stop();

Console.WriteLine("errors (production)");
{
    var prod2 = new EnigmaApp(new EnigmaOptions { Reactors = 1, Log = false, Development = false });
    prod2.Get("/boom", (req, res) => throw new InvalidOperationException("secret connection string"));
    prod2.Get("/bad", (req, res) => throw new HttpException(400, "page must be positive"));
    prod2.Get("/x", (req, res) => res.Send("x"));
    int p3 = prod2.Start(0);
    using var h3 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{p3}") };
    var b = await h3.GetAsync("/boom");
    string bt = await b.Content.ReadAsStringAsync();
    Check("prod 500 hides details", b.StatusCode == HttpStatusCode.InternalServerError && !bt.Contains("secret") && bt.Contains("request"), bt);
    var bad = await h3.GetAsync("/bad");
    Check("prod 4xx keeps client message", (await bad.Content.ReadAsStringAsync()).Contains("page must be positive"));
    var nf = await h3.GetAsync("/missing");
    Check("prod 404 does not list routes", !(await nf.Content.ReadAsStringAsync()).Contains("/boom"));
    prod2.Stop();
}

Console.WriteLine("registration errors");
{
    var a = new EnigmaApp(new EnigmaOptions { Log = false });
    a.Get("/dup", (req, res) => res.Send("1"));
    a.Get("/dup", (req, res) => res.Send("2"));
    try { a.Start(0); Check("duplicate route detected", false); }
    catch (RouteException ex) { Check("duplicate route detected with both locations", ex.Message.Contains("Program.cs:") && ex.Message.Split("Program.cs:").Length >= 3, ex.Message); }
    try { new EnigmaApp().Get("no-slash", (req, res) => default); Check("bad pattern", false); }
    catch (RouteException ex) { Check("bad pattern reports location", ex.Message.Contains("must start with '/'") && ex.Message.Contains("Program.cs:"), ex.Message); }
    var blocker = new EnigmaApp(new EnigmaOptions { Log = false, Reactors = 1 });
    blocker.Get("/", (req, res) => res.Send("x"));
    int bp = blocker.Start(0);
    try { new EnigmaApp(new EnigmaOptions { Log = false }).Start(bp); Check("port in use detected", false); }
    catch (InvalidOperationException ex) { Check("port in use explained", ex.Message.Contains("EADDRINUSE"), ex.Message); }
    blocker.Stop();
}

Console.WriteLine("load sanity");
{
    var l = new EnigmaApp(new EnigmaOptions { Log = false });
    l.Get("/", (req, res) => res.Send("ok"));
    int lp = l.Start(0);
    var tasks = Enumerable.Range(0, 64).Select(async _ =>
    {
        using var c = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{lp}") };
        for (int i = 0; i < 200; i++) if (await c.GetStringAsync("/") != "ok") return false;
        return true;
    }).ToArray();
    Check("64 connections x 200 requests", (await Task.WhenAll(tasks)).All(x => x));
    l.Stop();
}

try { Directory.Delete(uploadDir, true); } catch { }
Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

record Person(string Name, int Age);

sealed class PushStreamContent(Func<Stream, Task> write) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => write(stream);
    protected override bool TryComputeLength(out long length) { length = -1; return false; }
}
