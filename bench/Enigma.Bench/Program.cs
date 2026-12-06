using System.Text.Json;
using Enigma;

// TechEmpower-style endpoints, the same shape CallMeJerry's README uses.
var app = new EnigmaApp(new EnigmaOptions { Development = false, Log = false });

app.Get("/plaintext", static (req, res) => res.Send("Hello, World!"));
app.Get("/json", static (req, res) => res.Json(new Message("Hello, World!")));
app.Get("/user/:id", static (req, res) => res.Send(req.Param("id") ?? ""));
app.Get("/async", static async (req, res) =>
{
    await Task.Yield();
    await res.Send("Hello, World!");
});
// Three middleware layers in front, to show what the pipeline costs.
app.Get("/mw", static (req, res, next) => next(), static (req, res, next) => next(), static (req, res) => res.Send("Hello, World!"));

int port = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out int p) ? p : 8080;
Console.WriteLine($"enigma bench on :{port}");
app.Listen(port);

sealed record Message(string message);
