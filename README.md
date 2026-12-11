<img width="300" height="240" alt="Void Herald Over the Ruined Battlefield" src="https://github.com/user-attachments/assets/0a8f2650-b33a-4cea-a823-f8afc89a1237" />


# Enigma

An extremely fast, fully async, ExpressJS-style web microframework for .NET 

### Quickstart

```csharp
using Enigma;

var app = new EnigmaApp();

app.Use(Middlewares.Logger());
app.Use(async (req, res, next) => { await next(); res.Header("X-Powered-By", "Enigma"); });

app.Get("/", (req, res) => res.Send("Hello, World!"));

app.Get("/users/:id", async (req, res) =>
{
    var user = await db.FindAsync(req.Param<int>("id"));      // 400 if not an int
    if (user is null) throw new HttpException(404, "No such user");
    await res.Json(user);
});

app.Post("/upload", async (req, res) =>
{
    var form = req.Form();                                      // multipart/form-data or urlencoded
    foreach (var f in form.Files) await f.SaveToAsync(Path.Combine("uploads", f.SafeFileName));
    await res.Json(new { title = form["title"], files = form.Files.Count });
}).MaxBody(100 * 1024 * 1024);                                  // bigger limit for this route only

app.Listen(3000);                                               // blocks until Ctrl+C / SIGTERM
```
### Installation

```bash
dotnet new web
dotnet add package Enigma-Framework --version 1.0.0
```


### Full documentation in [DOCS](https://github.com/eyszu/enigma/blob/main/DOCS.md)
  
## Express concepts, in C#

| Express | Enigma |
| --- | --- |
| `app.use(fn)` / `app.use('/api', fn)` | `app.Use(mw)` / `app.Use("/api", mw)` |
| `(req, res, next)` | `async (req, res, next) => { ...; await next(); ... }` |
| `app.get/post/put/delete/patch/head/options` | `app.Get/Post/Put/Delete/Patch/Head/Options` |
| route-level middleware | `app.Get("/x", auth, handler)` (up to two) |
| `express.Router()` | `new Router()` + `app.Mount("/p", r)`, or `app.Group("/p", r => ...)` |
| `req.params.id` / `req.query.a` | `req.Param("id")`, `req.Param<int>("id")`, `req.Query("a")`, `req.Query("n", 10)` |
| `res.status(201).json(x)` | `res.Status(201).Json(x)` |
| `res.send / sendStatus / redirect / sendFile / cookie` | `res.Send / SendStatus / Redirect / SendFile / Cookie` |
| `res.locals` | `req.Items`, `req.Set(k, v)`, `req.Get<T>(k)` |
| error middleware | `app.OnError((ex, req, res) => ...)` |
| 404 handler | `app.NotFound((req, res) => ...)` |
| `express.static` | `app.Static("/public", "./wwwroot")` |

Middleware runs in registration order and only affects routes registered after it, exactly like Express.
Everything returns `ValueTask`, so a handler that finishes synchronously costs nothing and one that awaits frees the reactor
to serve other connections, then resumes on the same reactor thread. Patterns: `/users/:id`, `/files/{name}/raw`, `/static/*path`.

Built-in middleware: `Middlewares.Logger()`, `Cors()`, `RequestId()`, `Static(dir)`.

## Multipart

`req.Form()` parses `multipart/form-data` and `application/x-www-form-urlencoded` once per request.

- `form["name"]`, `form.GetAll("tag")`, `form.Files`, `form.File("avatar")`, `form.FilesNamed("photos")`
- `UploadedFile`: `FileName`, **`SafeFileName`** (no `../`, no control characters), `ContentType`, `Length`, `Data`, `OpenRead()`, `ToArray()`, `SaveToAsync(path)`
- Handles quoted/unquoted boundaries, preambles, binary data containing CRLF and boundary-like text, `filename*=UTF-8''...`, many files per field
- Limits (`EnigmaOptions.Form`): parts, field size, part header size. Per-route `.MaxBody(bytes)` and global `MaxBodySize`
- Malformed bodies are a **400 that says what is wrong** ("Part #2 is never closed...")
- Also in place: `Expect: 100-continue`, chunked request bodies, a 413 sent *before* the upload is read when `Content-Length` is over the limit

The body is buffered in memory (that is how the request path stays allocation-free), so set limits to what you can afford.
File data points into the request buffer: save or copy it before your handler returns.

## Debugging

- **Error pages.** In development an exception becomes a page (HTML in a browser, JSON for `Accept: application/json`, plain text for curl) with the
  exception and a hint, the failing source line with surrounding code, the request, the matched route and where it was registered, the middleware
  pipeline with an arrow at the layer that was running, the stack with your frames highlighted, and headers (secrets redacted).
- **Where things were registered.** Routes and middleware record `file:line` of the `app.Get(...)` call. The startup banner prints the route table.
  Duplicate routes, bad patterns and a port already in use fail at startup with the locations in the message.
- **Mistakes get explained, not silently ignored:** `next()` called twice, `res.Send` twice (forgotten `return`), a handler that never responds
  (answers empty and warns instead of hanging), header injection (`\r\n` in a header value), `req.Param<int>("id")` with `abc` (400 naming the parameter),
  invalid JSON (400 with the position), a 404 with "Did you mean: GET /users/:id".
- **Production** (`ENIGMA_ENV=production`): clients get only the status and a request id (4xx messages you threw are kept); the full exception is logged to stderr with the same id.
- `throw new HttpException(409, "Email taken")` anywhere in a handler or middleware sets the status.

## Options

```csharp
new EnigmaApp(new EnigmaOptions {
    Reactors = 0,                 // 0 = one per CPU
    Pin = false,                  // pin reactor threads to CPUs
    SpinMicroseconds = 0,         // busy-poll before sleeping: lower latency, burns CPU
    MaxBodySize = 8 * 1024 * 1024,
    MaxHeaderBytes = 16 * 1024,
    IdleTimeout = TimeSpan.FromSeconds(60),
    Development = null,           // null: on unless ENIGMA_ENV / DOTNET_ENVIRONMENT is Production
    Json = new(JsonSerializerDefaults.Web),
});
```
`app.Start(0)` starts without blocking on a free port and returns it (handy for tests); `app.Stop()` stops it.

## Limits to know about

- **Linux only** (epoll). On Windows use WSL2, on macOS use Docker. IPv4 only.
- HTTP/1.0 and 1.1 only; no TLS (put it behind nginx/Caddy/a load balancer); no WebSockets, SSE or streaming responses yet (responses are buffered, which is also why `Content-Length` is always exact).
- A handler that blocks (`.Result`, `Thread.Sleep`, sync I/O) stalls every connection on its reactor. Use `await`.
- No per-request timeout for handlers yet (idle keep-alive connections do time out).

## Benchmark

Measured it with `wrk` on this 2-vCPU machine, where `wrk` shares the CPUs with the server, so treat the numbers as rough:

| Test | Requests/sec |
| --- | --- |
| plaintext, 64 connections | about 200k |
| JSON | about 220k |
| plaintext, 16 requests pipelined per connection | about 2.0M |

## Real world example
- [Timeless](https://github.com/eyszu/timeless)
- [Mise](https://github.com/eyszu/mise)
  
## MIT License
