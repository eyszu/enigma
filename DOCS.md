# Enigma Technical Guide

Enigma is an Express-style web microframework for .NET, built directly on Linux epoll.
This guide covers how to use it, how it works, and how to debug and tune it.

- [1. Getting started](#1-getting-started)
- [2. Application lifecycle](#2-application-lifecycle)
- [3. Routing](#3-routing)
- [4. Middleware](#4-middleware)
- [5. Request](#5-request)
- [6. Response](#6-response)
- [7. JSON](#7-json)
- [8. Forms and multipart uploads](#8-forms-and-multipart-uploads)
- [9. Error handling](#9-error-handling)
- [10. Debugging guide](#10-debugging-guide)
- [11. Built-in middleware](#11-built-in-middleware)
- [12. Configuration reference](#12-configuration-reference)
- [13. Architecture and performance](#13-architecture-and-performance)
- [14. Deployment](#14-deployment)
- [15. Testing your app](#15-testing-your-app)
- [16. Limits and non-goals](#16-limits-and-non-goals)
- [17. Troubleshooting](#17-troubleshooting)

---

## 1. Getting started

**Requirements:** Linux (x64 or arm64), .NET 8 or newer.
On Windows use WSL2, on macOS use Docker or a Linux VM. Enigma throws `PlatformNotSupportedException` anywhere else.

Create a console project and reference Enigma:

```sh
dotnet new console -n MyApp && cd MyApp
dotnet add reference ../Enigma/src/Enigma/Enigma.csproj
```

`Program.cs`:

```csharp
using Enigma;

var app = new EnigmaApp();

app.Get("/", (req, res) => res.Send("Hello, World!"));
app.Get("/users/:id", (req, res) => res.Json(new { id = req.Param<int>("id") }));

app.Listen(3000);
```

```sh
dotnet run -c Release
curl localhost:3000/users/7        # {"id":7}
```

`Listen` prints a banner with the route table and blocks until `SIGINT` (Ctrl+C) or `SIGTERM`.

Use `-c Release` for anything performance related. Debug builds work but are slower.

---

## 2. Application lifecycle

| Member | Purpose |
| --- | --- |
| `new EnigmaApp(EnigmaOptions? options = null)` | Create an app. |
| `app.Listen(int port)` | Start, print the banner, block until SIGINT/SIGTERM, then stop. |
| `app.ListenAsync(int port, CancellationToken ct)` | Same, but returns a `Task` that completes when `ct` is cancelled. |
| `app.Start(int port)` | Start without blocking. Returns the bound port. Port `0` picks a free port. |
| `app.Stop()` / `app.Dispose()` | Stop all reactors and close all sockets. |
| `app.Port` | The bound port after `Start`. |
| `app.Routes` | Every registered route (after start), as `RouteInfo`. |
| `app.Settings` | The `EnigmaOptions` in use. |
| `app.Development` | Whether development mode is on (resolved at start). |

Routes and middleware must be registered **before** `Start`/`Listen`. Registration order matters (see [Middleware](#4-middleware)).

Startup validates everything and fails fast with a message that includes file and line:
- duplicate routes (both locations are named),
- malformed patterns (`/users//x`, `/:`, a wildcard that is not last, repeated parameter names),
- a port already in use (`EADDRINUSE`, even when another process also set `SO_REUSEPORT`),
- an invalid `Host`.

---

## 3. Routing

### 3.1 Registering routes

```csharp
app.Get("/items",        (req, res) => ...);
app.Post("/items",       (req, res) => ...);
app.Put("/items/:id",    (req, res) => ...);
app.Delete("/items/:id", (req, res) => ...);
app.Patch("/items/:id",  (req, res) => ...);
app.Head(...); app.Options(...);
```

Each verb has four overloads:

```csharp
Get(pattern, Handler handler)
Get(pattern, Action<Request, Response> handler)               // synchronous convenience
Get(pattern, Middleware before, Handler handler)
Get(pattern, Middleware before1, Middleware before2, Handler handler)
```

A **handler** is `(Request req, Response res) => ValueTask`. All of these are valid:

```csharp
app.Get("/a", (req, res) => res.Send("expression body"));          // res.Send returns ValueTask
app.Get("/b", async (req, res) => { await Task.Delay(10); await res.Send("async"); });
app.Get("/c", (req, res) => { res.Send("block body, no return needed"); });   // Action overload
```

Registration returns a `RouteInfo`, which lets you set a per-route body limit:

```csharp
app.Post("/upload", handler).MaxBody(200 * 1024 * 1024);
```

### 3.2 Patterns

| Pattern | Matches | Parameters |
| --- | --- | --- |
| `/` | the root | none |
| `/users` | `/users` and `/users/` | none |
| `/users/:id` | `/users/42` | `id = "42"` |
| `/files/{name}/raw` | `/files/readme/raw` | `name = "readme"` |
| `/static/*path` | `/static/css/app.css` | `path = "css/app.css"` |
| `/static/*` | same, parameter named `*` | `* = "css/app.css"` |

Rules:
- A parameter is a whole segment. It never matches an empty segment or contains `/`.
- A wildcard must be the last segment and needs at least one character.
- At each segment a **literal beats a parameter, and a parameter beats a wildcard**. If the literal branch leads nowhere, matching backtracks to the parameter.
- Matching is case-sensitive. A single trailing slash is ignored.
- Matching runs on the raw (still percent-encoded) path. `req.Param(...)` decodes the value.
- At most 16 parameters per route.

### 3.3 Automatic behaviour

- `HEAD` is answered by the `GET` route (headers and `Content-Length`, no body) unless you register a `HEAD` route.
- `OPTIONS` on a path that has other methods returns `204` with an `Allow` header.
- A path that matches but not for that method returns `405` with `Allow`.
- Anything else is `404`.

### 3.4 Routers and groups

```csharp
var api = new Router();
api.Use(AuthMiddleware);                       // only affects routes of this router
api.Get("/users", (req, res) => ...);
api.Get("/users/:id", (req, res) => ...);
app.Mount("/api/v1", api);

app.Group("/admin", admin =>                   // shorthand: create, configure, mount
{
    admin.Use(RequireAdmin);
    admin.Get("/stats", (req, res) => ...);
});
```

- Routers nest. A route's final pattern is the prefixes joined in order. Mount prefixes may contain parameters (`/orgs/:org`).
- Middleware on a router applies only to that router's routes registered after it, plus anything inherited from where it was mounted.
- Configure a router fully before the app starts. A router cannot be mounted on itself or in a cycle.

### 3.5 Not found

```csharp
app.NotFound((req, res) => res.Json(new { error = "nothing here", path = req.Path }));
```

The status is already 404 when your handler runs. App-level middleware still runs before it.

---

## 4. Middleware

### 4.1 The model

Middleware is `(Request req, Response res, Next next) => ValueTask`. It forms an onion: code before `await next()` runs on the way in, code after it on the way out.

```csharp
app.Use(async (req, res, next) =>
{
    var started = Stopwatch.GetTimestamp();
    await next();                                          // run the rest of the pipeline
    res.Header("X-Elapsed-Ms", Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("F1"));
});
```

- **Short-circuit** by not calling `next()`:
  ```csharp
  app.Use((req, res, next) => req.Header("x-key") == "secret" ? next() : res.Status(401).Send("no"));
  ```
- A middleware may call `next()` **at most once**. A second call throws an `InvalidOperationException` naming the middleware.
- `next()` is cheap: the delegates are created once per connection, so running a pipeline allocates nothing.

### 4.2 Ordering

```csharp
app.Use(A);                      // runs for every route below, and for 404s
app.Get("/x", ...);              // chain: A -> handler
app.Use(B);
app.Get("/y", ...);              // chain: A -> B -> handler
```

A middleware registered **after** a route does not run for that route (the same as Express). Middleware registered after all routes only runs for requests nothing matched.

### 4.3 Scoped and route-level middleware

```csharp
app.Use("/api", RateLimit);                       // only paths under /api (segment boundary, so /apix does not match)
app.Get("/admin", RequireAdmin, (req, res) => ...);              // before the handler, this route only
app.Get("/admin/x", RequireAdmin, AuditLog, (req, res) => ...);  // two layers
```

Path prefixes for `Use(prefix, ...)` must be literal (no parameters). The full request path is still available in `req.Path` (the prefix is not stripped).

### 4.4 Sharing data between layers

```csharp
app.Use((req, res, next) => { req.Set("user", LoadUser(req)); return next(); });
app.Get("/me", (req, res) => res.Json(req.Get<User>("user")));
```

`req.Items` is a lazily created dictionary that is cleared between requests.

---

## 5. Request

One `Request` instance is reused for every request on a connection. **Do not store it, or any span or memory taken from it, beyond the end of your handler's task.**

### 5.1 Line and headers

| Member | Notes |
| --- | --- |
| `Method` | `"GET"`, `"POST"`, ... |
| `Verb` | the same as the `Method` enum, for `switch` |
| `Path` | path without query, still percent-encoded |
| `PathBytes` | the same as a `ReadOnlySpan<byte>`, no allocation |
| `QueryString` | without the `?`, empty if none |
| `Url` | path plus `?query` |
| `Header(name)` / `req[name]` | first header with that name, any case, or `null` |
| `TryGetHeader(name, out ReadOnlySpan<byte> v)` | allocation-free |
| `AllHeaders()` | all headers in order received |
| `ContentType`, `ContentLength`, `Host` | convenience |
| `Cookie(name)` | one cookie value, decoded |
| `Ip` | remote IPv4 address |
| `Accepts("application/json")` | substring test on `Accept` |
| `Id` | short unique request id, also used in logs and production error pages |
| `Route` | the matched `RouteInfo`, or `null` |

### 5.2 Route parameters and query

```csharp
req.Param("id")                      // string? (percent-decoded), null if the route has no such parameter
req.Param<int>("id")                 // parsed; bad value => 400 naming the parameter
req.Query("page")                    // first value, decoded, or null
req.Query("page", 1)                 // typed with a default; bad value => 400
req.QueryAll("tag")                  // every value of ?tag=a&tag=b
req.QueryPairs()                     // everything
```

`Param<T>` and `Query<T>` work for any `IParsable<T>` (`int`, `long`, `Guid`, `DateTime`, `decimal`, enums via your own type, ...), using the invariant culture.
Asking for a parameter name the route does not have is a programming error: it throws with the list of the route's real parameters.

### 5.3 Body

The whole body is read before your handler runs (up to the size limit). Chunked bodies are already decoded.

| Member | Notes |
| --- | --- |
| `Body` | `ReadOnlySpan<byte>` (cannot be used across `await`) |
| `BodyMemory` | `ReadOnlyMemory<byte>` (can be used across `await`, still invalid after the handler) |
| `HasBody` | `true` when the body is non-empty |
| `Text()` | UTF-8 string |
| `Json<T>()` | deserialize, see [JSON](#7-json) |
| `Form()` | multipart or urlencoded, see [section 8](#8-forms-and-multipart-uploads) |
| `IsMultipart`, `IsUrlEncoded` | content-type checks |

---

## 6. Response

One `Response` is reused per connection. The body is built in the connection's send buffer and written to the socket after the pipeline returns.

### 6.1 Status and headers

```csharp
res.Status(201)                          // returns Response, chainable
res.Header("Cache-Control", "no-store")  // set (replaces an earlier value)
res.Append("Set-Cookie", "...")          // add another value with the same name
res.GetHeader("X-Thing")                 // read back what you set
res.Type("json")                         // Content-Type shorthand: json, html, text, xml, css, js, bin, or a full media type
res.Cookie("sid", "abc", new CookieOptions { MaxAge = TimeSpan.FromDays(7), Secure = true })
res.ClearCookie("sid")
res.Close()                              // close the connection after this response
res.StatusCode                           // current status
```

- `Content-Length` and `Transfer-Encoding` are computed by Enigma and cannot be set by hand.
- Header names and values containing CR, LF or NUL throw an `ArgumentException` at the call site (header injection guard).
- `Date` and `Server: Enigma` are added automatically.
- Status `1xx`, `204` and `304` never carry a body or `Content-Length`.
- `Set-Cookie` defaults: `Path=/; HttpOnly; SameSite=Lax`.

### 6.2 Sending

Every sending method finishes the response and returns a `ValueTask` you can `await` or return.

| Method | Content-Type if you did not set one |
| --- | --- |
| `Send(string)` | `text/plain; charset=utf-8` |
| `Send(byte[])` / `Send(ReadOnlySpan<byte>)` | `application/octet-stream` |
| `Text(string)` | `text/plain; charset=utf-8` |
| `Html(string)` | `text/html; charset=utf-8` |
| `Json<T>(value)` | `application/json` |
| `SendStatus(int)` | status reason phrase as text, for example `404` gives `Not Found` |
| `Redirect(url, code = 302)` | sets `Location` |
| `End()` | whatever was written so far |
| `SendFile(path, contentType?)` | by file extension |

**Incremental writes.** `Write(string)` and `Write(ReadOnlySpan<byte>)` append without finishing; finish with `End()` or any `Send*`.
`Response` is an `IBufferWriter<byte>`, so serializers can write straight into the send buffer.

**Sending twice is an error.** After the response is finished, any further write throws an `InvalidOperationException`:
"The response to GET /x was already sent... forgot to 'return' after sending, or called next() after responding".

**A handler that never sends** gets an empty response with the current status (it does not hang). In development it also adds an `X-Enigma-Warning` header and logs a warning.

### 6.3 Files

```csharp
await res.SendFile("/srv/reports/q3.pdf");
app.Static("/assets", "./wwwroot");
```

`SendFile` reads asynchronously into the response buffer, so it is meant for small and medium files. It rejects files over 256 MB and answers `404` for a missing file.
For large downloads use a CDN or let a reverse proxy serve the file.

---

## 7. JSON

Enigma uses `System.Text.Json` with `JsonSerializerDefaults.Web` (camelCase, case-insensitive reads). Change it once:

```csharp
new EnigmaApp(new EnigmaOptions { Json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true } });
```

```csharp
var dto = req.Json<CreateUser>();                    // 400 on empty body, bad JSON, or JSON null
await res.Json(new { ok = true });
await res.Json(value, MyJsonContext.Default.User);   // source-generated, trimming/AOT friendly
await res.Json(value, customOptions);                // one-off options
```

`Response.Json` serializes directly into the send buffer through a reused `Utf8JsonWriter`, so there is no intermediate `string` or `byte[]`.
Invalid JSON produces `400 Invalid JSON for CreateUser: <System.Text.Json message with line and position>`.

---

## 8. Forms and multipart uploads

```csharp
FormData form = req.Form();
```

`Form()` accepts `multipart/form-data` and `application/x-www-form-urlencoded`. Parsing happens once per request and is cached.
Any other content type is `415`.

### 8.1 Reading fields and files

```csharp
string? name  = form["name"];                    // first field with that name, or null
string[] tags = form.GetAll("tag");
UploadedFile? avatar = form.File("avatar");
foreach (var photo in form.FilesNamed("photos")) { ... }
foreach (var f in form.Fields) Console.WriteLine($"{f.Name}={f.Value}");
foreach (var f in form.Files)  Console.WriteLine($"{f.Name}: {f.FileName} ({f.Length} bytes)");
```

`UploadedFile`:

| Member | Notes |
| --- | --- |
| `Name` | the form field name |
| `FileName` | as sent by the client. **Never use it as a path.** |
| `SafeFileName` | directory part and control characters removed, leading dots trimmed, `"upload"` if nothing is left |
| `ContentType` | the part's `Content-Type`, default `application/octet-stream` |
| `Length`, `Data` | size and bytes as `ReadOnlyMemory<byte>` |
| `Headers` | all part headers |
| `ToArray()`, `ReadText()`, `OpenRead()` | copy out, decode as UTF-8, or read as a `Stream` |
| `SaveToAsync(path, ct)` | async write to disk (creates or overwrites) |

### 8.2 A complete upload handler

```csharp
app.Post("/upload", async (req, res) =>
{
    var form = req.Form();
    var saved = new List<object>();

    foreach (var file in form.Files.Where(f => f.Length > 0))       // browsers send empty parts for unused file inputs
    {
        string path = Path.Combine(uploadDir, $"{Guid.NewGuid():N}-{file.SafeFileName}");
        await file.SaveToAsync(path);
        saved.Add(new { file.SafeFileName, file.ContentType, file.Length });
    }

    await res.Json(new { title = form["title"], saved });
}).MaxBody(100 * 1024 * 1024);
```

```sh
curl -F title=hello -F "photo=@cat.png" -F "doc=@notes.pdf" http://localhost:3000/upload
```

### 8.3 What the parser handles

- Quoted and unquoted boundaries, a preamble and an epilogue
- Binary data containing CRLF or text that looks like a boundary (the real delimiter is `CRLF--boundary`)
- Parameters with quoted-string escapes and RFC 5987 `filename*=UTF-8''na%C3%AFve.txt`
- Multiple files under one field name, and files without a `Content-Type`
- Part headers decoded as UTF-8
- Bodies sent chunked, and `Expect: 100-continue` (Enigma sends `100 Continue` before the client uploads)

### 8.4 Limits

| Limit | Default | Where | Failure |
| --- | --- | --- | --- |
| Request body | 8 MB | `EnigmaOptions.MaxBodySize`, or `.MaxBody(bytes)` per route | `413` |
| Parts per body | 1000 | `EnigmaOptions.Form.MaxParts` | `413` |
| Non-file field size | 1 MB | `Form.MaxFieldBytes` | `413` |
| Part header block | 8 KB | `Form.MaxPartHeaderBytes` | `431` |
| Urlencoded fields | 2000 | `Form.MaxUrlencodedFields` | `413` |

When `Content-Length` is already over the limit, Enigma answers `413` **before reading the upload**, then half-closes and drains the connection so the client reliably sees the response instead of a reset.
Chunked bodies are checked as chunks arrive.

### 8.5 Errors

Malformed multipart bodies throw `MultipartException` (a `400`) with a precise message:

- `The multipart Content-Type has no boundary parameter`
- `Part #2 is never closed: the boundary '--X' does not follow it. The upload may be truncated.`
- `Part #1 has no Content-Disposition header.`
- `The field 'bio' is 2,000,000 bytes, over FormLimits.MaxFieldBytes... If it is a file, the client should send a filename.`

### 8.6 Memory model

The body is buffered in memory, and `UploadedFile.Data` is a view into that buffer.
**Save or copy files before your handler returns.** Size `MaxBody` to what you can afford per concurrent upload (memory is roughly body size times concurrent uploads).
This is not a streaming parser: do not use it for multi-gigabyte uploads.

---

## 9. Error handling

### 9.1 Throwing

Anything thrown from middleware or a handler, synchronously or after an `await`, is caught and turned into a response. The connection stays usable.

```csharp
throw new HttpException(404, "No such user");          // 404, message shown to the client
throw new HttpException(409, "Email already taken");
var ex = new HttpException(429, "Slow down"); ex.Headers["Retry-After"] = "30"; throw ex;
throw new InvalidOperationException("db down");        // 500
```

| Exception | Status |
| --- | --- |
| `HttpException` | its `Status` |
| `MultipartException` | 400 (or 413/431 for limits) |
| anything else | 500 |

Client-visible messages: for an `HttpException` below 500, the message is sent to the client in every mode.
Everything else shows only the reason phrase in production, and full detail in development.

### 9.2 Custom handler

```csharp
app.OnError((ex, req, res) =>
{
    var status = ex is HttpException h ? h.Status : 500;
    res.Status(status).Json(new { error = status == 500 ? "internal" : ex.Message, id = req.Id }).GetAwaiter().GetResult();
});
```

- The handler is **synchronous**. `res.Json/Send` complete synchronously, so calling `.GetAwaiter().GetResult()` on them is safe.
- The response has already been reset when your handler is called.
- If your handler throws, Enigma falls back to the default page and includes both exceptions.
- Log asynchronously by firing and forgetting a task, never by blocking.

### 9.3 Protocol errors

Requests that never reach your code are answered by the server with a plain text status and close the connection:

| Situation | Status |
| --- | --- |
| Malformed request line, bad header name, bare CR/LF in a header, obsolete line folding | 400 |
| `Content-Length` and `Transfer-Encoding` together (request smuggling guard) | 400 |
| Request line + headers over `MaxHeaderBytes`, or more than `MaxHeaders` headers | 431 |
| Body over the limit | 413 |
| Unknown method, or a transfer coding other than `chunked` | 501 |
| Protocol other than HTTP/1.0 or 1.1 | 505 |

In development the response body and a stderr line say exactly what was wrong.

---

## 10. Debugging guide

### 10.1 Development mode

On by default. Turned off when `ENIGMA_ENV`, `DOTNET_ENVIRONMENT` or `ASPNETCORE_ENVIRONMENT` is `Production`, or by `EnigmaOptions.Development = false`.
In development Enigma:

- prints the route table at startup,
- renders detailed error pages,
- logs warnings for rejected requests and silent handlers,
- lists suggestions on a 404.

**Turn it off in production.** The error pages expose source code, paths and request bodies.

### 10.2 The error page

Content is negotiated from the request:

| Request | Format |
| --- | --- |
| `Accept` contains `text/html` (a browser) | HTML page |
| `Accept` contains `json`, or the request `Content-Type` is JSON | JSON object |
| anything else (curl) | plain text |

A page contains:

1. **Status, exception type, message.**
2. **Hint.** A suggestion for common causes (null reference, bad JSON, multipart problems, 413/415, double send, `next()` twice, permissions).
3. **Thrown at.** The first stack frame in your code with the source file and line, plus about 7 lines of code around it with the failing line marked. The source file must exist at the path it was compiled from, which is true when you run from your checkout.
4. **Request.** Method, URL, request id, client IP, matched route and **where that route was registered**, route parameters, query values, body preview (first 1000 characters of text bodies, size only for binary).
5. **Pipeline.** Every layer that was in the chain, each with the file and line of its `Use`/`Get` call. An arrow marks the deepest layer that had started when the error happened.
6. **Stack**, with your frames emphasized and framework frames dimmed. Lambdas and async state machines are shown as `(lambda)` or by method name.
7. **Caused by**: the inner exception chain.
8. **Headers**, with `Authorization`, `Cookie`, `Set-Cookie`, `Proxy-Authorization` and `X-Api-Key` redacted.

JSON form: `error, status, type, message, hint, requestId, location, code, request{...}, pipeline[], stack[]`.

```sh
curl -s -H 'Accept: application/json' localhost:3000/boom | jq .
```

### 10.3 Console output

Errors go to stderr, one block per failure (color when attached to a terminal; set `NO_COLOR=1` to disable):

```
[enigma] error GET /users/9 -> 500  NullReferenceException: Object reference not set...  [request 2-1]
         at /src/MyApp/Program.cs:42 in Program.(lambda)
         route GET /users/:id registered at Program.cs:38
```

In production the line carries the request id and the **full exception text** (stack trace), and the client only receives the id, so you can match a user report to a log entry.

### 10.4 Mistakes Enigma explains

| Mistake | What you get |
| --- | --- |
| Duplicate route | Startup `RouteException` naming both registration sites |
| Bad pattern | Startup `RouteException` with the file and line |
| Port in use | `could not bind 0.0.0.0:3000: EADDRINUSE: that port is already in use (find the owner with: ss -ltnp | grep <port>)` |
| `next()` twice | Names the middleware (kind and file:line) and the request |
| `res.Send` twice | Names the request, suggests a missing `return` |
| Handler never responds | Empty response, `X-Enigma-Warning` header, warning log (no hung connection) |
| Newline in a header value | `ArgumentException` at the `res.Header(...)` call, so the stack points at your line |
| `req.Param("Id")` when the route says `:id` | Lists the route's actual parameter names |
| `req.Param<int>("id")` with `abc` | `400 Route parameter 'id' must be a valid Int32, but it was 'abc'.` |
| Wrong URL | `404 Cannot GET /usr/5. Did you mean: GET /users/:id (Program.cs:20)` |
| Wrong method | `405` with an `Allow` header and the list of accepted methods |

### 10.5 Tips

- A request id is available as `req.Id`. Add `Middlewares.RequestId()` to echo it as `X-Request-Id`.
- `Middlewares.Logger()` prints `METHOD /url status 1.23ms` per request. Pass `Action<string>` to send it to your own logger.
- To see exactly which layers run for a route, send a request that fails or inspect `app.Routes[i].Pattern/Location`.
- An exception thrown **inside your `OnError`** is reported together with the original one.
- If CPU is high with no traffic, check for a handler or middleware blocking a reactor (see [Troubleshooting](#17-troubleshooting)).

---

## 11. Built-in middleware

### `Middlewares.Logger(Action<string>? write = null)`
One line per request after it completes. Default writer is `Console.WriteLine`. Console output is synchronous, so avoid it in benchmarks.

### `Middlewares.Cors(CorsOptions? options = null)`
Adds `Access-Control-Allow-Origin` and answers preflight requests (an `OPTIONS` carrying `Access-Control-Request-Method`) with `204`.

| `CorsOptions` | Default |
| --- | --- |
| `Origin` | `*` |
| `Methods` | `GET, POST, PUT, PATCH, DELETE, OPTIONS` |
| `Headers` | `Content-Type, Authorization` |
| `Credentials` | `false` |
| `MaxAgeSeconds` | `600` |

Register it first so that preflight requests are answered even for paths that have no `OPTIONS` route.

### `Middlewares.RequestId()`
Sets `X-Request-Id`, reusing a client-supplied id when it is at most 128 characters of letters, digits, `-` and `_`.

### `Middlewares.Static(directory, urlPrefix = "")` / `app.Static(urlPrefix, directory)`
Serves `GET`/`HEAD` for files under `directory`. A directory serves its `index.html`. Unknown paths call `next()`.
Path traversal (`..`, encoded or not) is rejected with `403`. Files are read asynchronously and buffered (see `SendFile`).

```csharp
app.Static("/assets", "./wwwroot");
```

---

## 12. Configuration reference

```csharp
var app = new EnigmaApp(new EnigmaOptions { ... });
```

| Option | Default | Meaning |
| --- | --- | --- |
| `Host` | `0.0.0.0` | IPv4 address to bind. Use `127.0.0.1` behind a local proxy. |
| `Reactors` | `0` | Reactor threads. `0` = one per CPU in the process's affinity mask (cpuset). A container CPU *quota* (`--cpus=2`) is not detected, so set `Reactors` explicitly there. |
| `Pin` | `false` | Pin each reactor to a CPU. Helps on dedicated machines, can hurt on shared ones. |
| `SpinMicroseconds` | `0` | Busy-poll epoll for this long before sleeping. Lowers latency, burns CPU. |
| `MaxBodySize` | 8 MB | Request body limit (per-route override: `.MaxBody`). |
| `MaxHeaderBytes` | 16 KB | Request line plus headers. |
| `MaxHeaders` | 100 | Header count. |
| `IdleTimeout` | 60 s | Idle keep-alive connections are closed after this. Checked once a second. |
| `Backlog` | 4096 | `listen()` backlog. The kernel may cap it at `net.core.somaxconn`. |
| `MaxEvents` | 512 | Events handled per epoll wake-up. |
| `Form` | see 8.4 | Multipart and urlencoded limits. |
| `Development` | `null` | `null` = decide from environment variables; otherwise force on/off. |
| `Log` | `true` | Banner and console errors. Set `false` in tests. |
| `Json` | Web defaults | Serializer options for `req.Json` and `res.Json`. |

Environment variables: `ENIGMA_ENV`, `DOTNET_ENVIRONMENT`, `ASPNETCORE_ENVIRONMENT` (development/production), `NO_COLOR` (disable colored logs).

---

## 13. Architecture and performance

### 13.1 Threading model

```
            SO_REUSEPORT listeners (one per reactor, kernel spreads connections)
 client --> [ reactor 0 : epoll + connections ]   [ reactor 1 : epoll + connections ] ...
                     |                                       |
              parse -> route -> pipeline -> write     (all on the reactor thread)
```

- Each reactor is one thread with its own epoll instance, listener, connection table and buffers. A connection lives on exactly one reactor, so connection state needs **no locks**.
- Sockets are non-blocking and edge-triggered. A reactor reads until the socket is drained, parses every complete request in the buffer (pipelining), and flushes all the responses in a single `send`.

### 13.2 Sync and async handlers

- If the handler's `ValueTask` is already complete when it returns, the response is written immediately on the reactor thread (**the fast path**).
- If it is not, the connection is parked. When the task completes (on whichever thread ran the continuation), the connection is queued back to its own reactor via an `eventfd` wake-up, and the reactor writes the response. **Your code after an `await` may run on a thread-pool thread, but connection I/O is always done by the owner reactor.**
- Pipelined requests on a parked connection wait their turn, so responses always leave in request order.

Rule of thumb: never block in a handler (`.Result`, `.Wait()`, `Thread.Sleep`, synchronous database or file I/O), because it stalls every connection on that reactor. Use `await`.

### 13.3 What makes the fast path fast

- Request parsing works on spans over a pinned buffer that is handed directly to `recv`. Header names and values stay as offsets, and strings are created only when you ask for them (`req.Path`, `req.Header(...)`). For zero-allocation access use `req.PathBytes` and `req.TryGetHeader`.
- The router is a segment trie over bytes. Parameters are recorded as offsets.
- `Request`, `Response`, the `Next` delegates and the pipeline executor are created once per connection and reused.
- The response head is written **immediately in front of the body inside the same buffer** (a reserved gap is filled in once the body length is known), so a typical response is not copied at all.
- `Date` header formatting is cached per second.
- Non-blocking syscalls (`recv`, `send`, `accept4`, `epoll_ctl`) skip the GC transition.
- Idle connections are swept once a second.

### 13.4 Memory per connection

About 8 KB of pinned buffers (4 KB receive, 4 KB send) plus a few objects. Buffers grow for large bodies and are shrunk back after a request if they exceed 256 KB.

### 13.5 Benchmark guidance

```sh
dotnet build bench/Enigma.Bench -c Release
PORT=8080 dotnet bench/Enigma.Bench/bin/Release/net8.0/Enigma.Bench.dll
wrk -t2 -c128 -d15s --latency http://127.0.0.1:8080/plaintext
```

- Run the load generator on a **different machine** or at least give it its own cores. A shared 2-core box understates throughput.
- Use `Development = false` and `Log = false`, and don't add the console `Logger` middleware.
- Warm up for a few seconds first (JIT tiering).
- For pipelined tests (`wrk -s pipeline.lua`, 16 requests per write) expect several times the non-pipelined rate.
- `Pin = true` plus `SpinMicroseconds = 20..50` can reduce tail latency on dedicated cores.
- Garbage collection: workstation non-concurrent GC (`<ConcurrentGarbageCollection>false</ConcurrentGarbageCollection>`) gives steadier latency for this workload. The request path allocates nothing, so allocations come from your handlers.
- `bench/compare.sh` helps compare against another framework with the same load.

---

## 14. Deployment

### Run in a container

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish MyApp -c Release -o /out

FROM mcr.microsoft.com/dotnet/runtime:8.0
WORKDIR /app
COPY --from=build /out .
ENV ENIGMA_ENV=production
EXPOSE 3000
ENTRYPOINT ["dotnet", "MyApp.dll"]
```

Enigma calls `libc` directly and has been tested on glibc (Ubuntu). Alpine/musl images are untested, so prefer the Debian/Ubuntu-based runtime image.

### Production checklist

- `ENIGMA_ENV=production` so clients never see source or stack traces.
- **TLS:** Enigma speaks plain HTTP. Terminate TLS at nginx, Caddy, HAProxy or your cloud load balancer.
- Bind to `127.0.0.1` when a proxy on the same host fronts it. Behind a proxy, `req.Ip` is the proxy's address. Read `X-Forwarded-For` from `req.Header(...)` yourself, and only trust it from your proxy.
- Raise the file-descriptor limit for many connections (`ulimit -n 65536` or `LimitNOFILE=` in systemd).
- Set `MaxBodySize` and `.MaxBody()` deliberately. Memory is roughly body size times concurrent uploads.
- Handle `SIGTERM`: `Listen` stops the reactors and closes sockets. Requests that are mid-flight when stopping are dropped, so drain traffic at the load balancer first.
- Put a limit on the proxy for slow clients (request/header timeouts). Enigma closes idle connections but has no per-request handler timeout.

### systemd example

```ini
[Service]
ExecStart=/usr/bin/dotnet /opt/myapp/MyApp.dll
Environment=ENIGMA_ENV=production
Environment=DOTNET_gcServer=0
LimitNOFILE=65536
Restart=always
```

---

## 15. Testing your app

Start the app on a free port in-process and use `HttpClient`:

```csharp
var app = new EnigmaApp(new EnigmaOptions { Reactors = 1, Log = false });
app.Get("/", (req, res) => res.Send("ok"));

int port = app.Start(0);
using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

Assert.Equal("ok", await http.GetStringAsync("/"));
app.Stop();
```

Each app uses its own reactors and port, so tests can run side by side. To see the debug output you would normally get, leave `Development` at its default.

The repository's own suite (`tests/Enigma.Tests`) is a good source of examples for multipart, chunked bodies, pipelining over raw sockets, malformed requests, and error rendering:

```sh
dotnet run -c Release --project tests/Enigma.Tests
```

---

## 16. Limits and non-goals

- **Linux only** (epoll). IPv4 only.
- **HTTP/1.0 and HTTP/1.1** only. No HTTP/2, HTTP/3, or TLS.
- **No WebSockets, Server-Sent Events, or streaming responses.** Responses are fully buffered, which is why `Content-Length` is always exact.
- **Request bodies are buffered in memory**, not streamed. Not suitable for multi-GB uploads.
- **No per-handler timeout** or cancellation token tied to the client disconnecting.
- **No built-in compression, sessions, or authentication.** Write them as middleware or use a reverse proxy.
- Handlers must not block the reactor thread.
- `OnError` handlers are synchronous.
- A sub-router's middleware does not run for requests that match nothing (404/405).

---

## 17. Troubleshooting

| Symptom | Likely cause and fix |
| --- | --- |
| `PlatformNotSupportedException` at start | Not running on Linux. Use WSL2 or a container. |
| `EADDRINUSE` at start | Another process holds the port: `ss -ltnp \| grep 3000`. |
| `EACCES` binding a port | Ports below 1024 need root or `CAP_NET_BIND_SERVICE`. |
| `EMFILE` in the log under load | Out of file descriptors. Raise `ulimit -n`. |
| All requests are 404 | The banner lists no routes, or a route was registered after `Listen`. Routes must be registered before starting. |
| A middleware does not run for my route | It was registered after that route. Move `app.Use(...)` above it. |
| A request hangs | A handler awaits something that never completes, or blocks synchronously. A handler that simply forgets to send does **not** hang (it answers empty, with a warning). |
| Throughput stalls, one core at 100% | A handler is blocking a reactor (`.Result`, `Thread.Sleep`, sync I/O). Make it `async`. |
| `413` on a small upload | Limit is 8 MB by default. Use `.MaxBody(...)` on the route or raise `MaxBodySize`. |
| `415` from `req.Form()` | The client did not send `multipart/form-data` or `application/x-www-form-urlencoded`. For JSON use `req.Json<T>()`. |
| `400 multipart ... no boundary` | The client set the multipart `Content-Type` by hand without a boundary. Let the HTTP client library generate it. |
| Empty `FormData.Files` entries with `Length == 0` | Browsers send an empty part for an unselected file input. Filter on `Length > 0`. |
| Reading `req.Body` after the handler returned shows garbage | Request memory is reused. Copy what you need (`ToArray()`, `Text()`) before returning. |
| No source snippet in the error page | The `.cs` file is not on disk at its build-time path (for example, running a published build elsewhere), or no `.pdb` is present. |
| `X-Enigma-Warning: handler finished without sending a response` | The handler ended without `Send/Json/End` and without calling `next()`. Add the missing response. |
| Compile error "cannot convert lambda to Handler" | Return the `ValueTask` (`return res.Send(...)`) or use a block body with no return (the `Action` overload), or mark the lambda `async`. |
