// AlphaBridge: runs AlphaDefect's observation encoder inside the live game and
// serves the frames over HTTP on 127.0.0.1:8129 (combat decisions only, for now).
//
//   GET  /health        -> {"ok":true, "vocab":N}
//   GET  /obs           -> binary frame (Observation.Serialize) for the current combat decision
//   GET  /obs.json      -> summary: decision kind, candidate labels, token/candidate counts, unknown vocab keys
//   POST /act?i=N       -> runs candidate N of the decision built by the last /obs call
using System.Net;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using Sts2Headless;

namespace AlphaBridge;

[ModInitializer(nameof(Initialize))]
public static class BridgeMod
{
    const string Prefix = "[AlphaBridge]";
    const string Url = "http://127.0.0.1:8129/";
    static SynchronizationContext? _ctx;
    static HttpListener? _http;
    static Decision? _last;
    static readonly RunSession Run = new() { CombatOnly = false };

    public static string VocabPath =>
        Environment.GetEnvironmentVariable("ALPHABRIDGE_VOCAB")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Games/AlphaDefect/game-v0.114.0/engine/catalog/vocab.txt");

    public static bool RouteSummary => Environment.GetEnvironmentVariable("ALPHABRIDGE_ROUTE_SUMMARY") != "0";

    public static int ObsFormat =>
        int.TryParse(Environment.GetEnvironmentVariable("ALPHABRIDGE_OBS_FORMAT"), out var f) ? f : 28;

    public static void Initialize()
    {
        _ctx = SynchronizationContext.Current;
        Vocab.Load(VocabPath);
        Log.Info($"{Prefix} vocab {Vocab.Count} keys from {VocabPath}; obs format {ObsFormat}");
        if (Vocab.Count <= 2) Log.Error($"{Prefix} vocab missing: frames would be all <unk>");
        _http = new HttpListener();
        _http.Prefixes.Add(Url);
        _http.Start();
        _ = Task.Run(Serve);
        Log.Info($"{Prefix} listening on {Url}");
    }

    static Task<T> OnGame<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ctx!.Post(_ => { try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); } }, null);
        return tcs.Task;
    }

    public static Task<T> OnGameAsync<T>(Func<Task<T>> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ctx!.Post(async _ => { try { tcs.SetResult(await f()); } catch (Exception e) { tcs.SetException(e); } }, null);
        return tcs.Task;
    }

    public static Task OnGameAsync(Func<Task> f) => OnGameAsync<bool>(async () => { await f(); return true; });

    static async Task Serve()
    {
        while (_http!.IsListening)
        {
            HttpListenerContext c;
            try { c = await _http.GetContextAsync(); } catch { break; }
            _ = Task.Run(() => Handle(c));
        }
    }

    static async Task Handle(HttpListenerContext c)
    {
        byte[] body; string type = "application/json"; int code = 200;
        try
        {
            string path = c.Request.Url!.AbsolutePath;
            if (path == "/health")
                body = Json(new { ok = true, vocab = Vocab.Count, obs_format = ObsFormat });
            else if (path == "/obs")
            {
                int? fmt = int.TryParse(c.Request.QueryString["format"], out var fq) ? fq : null;
                var (frame, step) = await OnGame(() => Step(fmt));
                c.Response.AddHeader("X-Step", step.Kind.ToString());
                c.Response.AddHeader("X-Note", Uri.EscapeDataString(step.Note));
                if (frame != null) { body = frame; type = "application/octet-stream"; }
                else body = Json(new { step = step.Kind.ToString(), note = step.Note });
            }
            else if (path == "/obs.json")
                body = await OnGame(() => Summary());
            else if (path == "/last.json")
                body = Json(new { kind = _last?.Kind.ToString(), context = _last?.Context, labels = _last?.Choices.Select(ch => ch.Label).ToArray() ?? Array.Empty<string>(),
                                  unknown_vocab = Vocab.Missing.Keys.ToArray() });
            else if (path == "/act" && c.Request.HttpMethod == "POST")
            {
                int i = int.Parse(c.Request.QueryString["i"] ?? "-1");
                body = await OnGameAsync(() => Act(i));
            }
            else { code = 404; body = Json(new { error = "not found" }); }
        }
        catch (Exception e)
        {
            code = 500;
            body = Json(new { error = e.GetBaseException().GetType().Name, message = e.GetBaseException().Message, trace = e.ToString() });
        }
        c.Response.StatusCode = code;
        c.Response.ContentType = type;
        await c.Response.OutputStream.WriteAsync(body);
        c.Response.Close();
    }

    static byte[] Json(object o) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o));

    static Player Me => RunSession.State.Players[0];

    static (byte[]? frame, LiveStep step) Step(int? format = null)
    {
        var step = LiveDecisions.Build(Run);
        _last = step.Decision;
        if (step.Kind != StepKind.Decision || _last == null) return (null, step);
        Observation.FormatOverride = format ?? ObsFormat;   // the driver passes its checkpoint's obs_format
        Observation.RouteSummary = RouteSummary;   // the checkpoint's config: route_summary = true
        Vocab.Missing.Clear();
        return (Observation.Build(Run, _last, true).Serialize(), step);
    }

    static byte[] Summary()
    {
        var (frame, step) = Step();
        return Json(new
        {
            step = step.Kind.ToString(), note = step.Note,
            kind = _last?.Kind.ToString(), context = _last?.Context,
            labels = _last?.Choices.Select(ch => ch.Label).ToArray() ?? Array.Empty<string>(),
            unknown_vocab = Vocab.Missing.Keys.ToArray(),
            bytes = frame?.Length ?? 0,
        });
    }

    static async Task<byte[]> Act(int i)
    {
        if (_last == null || i < 0 || i >= _last.Choices.Count)
            return Json(new { ok = false, error = "no such candidate; call /obs first" });
        var ch = _last.Choices[i];
        _last = null;
        Run.Steps++;   // headless RunSession.Choose counts one step per chosen candidate
        var t = ch.Run();
        var done = await Task.WhenAny(t, Task.Delay(8000));
        if (done == t && t.IsFaulted) return Json(new { ok = false, ran = ch.Label, error = t.Exception!.GetBaseException().Message });
        return Json(new { ok = true, ran = ch.Label, finished = done == t });
    }

}
