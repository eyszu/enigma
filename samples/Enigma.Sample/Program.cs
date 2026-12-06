using Enigma;

var app = new EnigmaApp();
var users = new Dictionary<int, User> { [1] = new(1, "Ada"), [2] = new(2, "Linus") };
string uploads = Path.Combine(Path.GetTempPath(), "enigma-uploads");
Directory.CreateDirectory(uploads);

// Middleware runs in registration order, like Express.
app.Use(Middlewares.Logger());
app.Use(Middlewares.RequestId());
app.Use(async (req, res, next) =>
{
    // code before next() runs on the way in, code after it on the way out
    try { await next(); }
    finally { res.Header("X-Powered-By", "Enigma"); }
});

app.Get("/", (req, res) => res.Send("Hello from Enigma"));

app.Get("/users/:id", async (req, res) =>
{
    int id = req.Param<int>("id");                       // 400 with a clear message if it isn't an int
    await Task.Delay(10);                                // real async work: the reactor serves others meanwhile
    if (!users.TryGetValue(id, out var user))
        throw new HttpException(404, $"No user {id}");
    await res.Json(user);
});

app.Post("/users", (req, res) =>
{
    var input = req.Json<NewUser>();                      // 400 with the JSON error if the body is bad
    var user = new User(users.Keys.Max() + 1, input.Name);
    users[user.Id] = user;
    return res.Status(201).Json(user);
});

// multipart/form-data: fields and files. Raise the body limit just for this route.
app.Post("/upload", async (req, res) =>
{
    var form = req.Form();
    var saved = new List<object>();
    foreach (var file in form.Files)
    {
        await file.SaveToAsync(Path.Combine(uploads, file.SafeFileName));   // SafeFileName strips ../ tricks
        saved.Add(new { file.SafeFileName, file.ContentType, file.Length });
    }
    await res.Json(new { title = form["title"], saved });
}).MaxBody(100 * 1024 * 1024);

// Routers can be grouped and carry their own middleware.
app.Group("/admin", admin =>
{
    admin.Use((req, res, next) => req.Header("x-admin") == "yes" ? next() : res.Status(403).Send("admins only"));
    admin.Get("/stats", (req, res) => res.Json(new { users = users.Count }));
});

app.Get("/boom", (req, res) => throw new InvalidOperationException("try this in a browser to see the error page"));

app.Listen(int.TryParse(Environment.GetEnvironmentVariable("PORT"), out int port) ? port : 3000);

record User(int Id, string Name);
record NewUser(string Name);
