using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace HSPI_WLED.Core
{
    /// <summary>
    /// Talks to one WLED controller.
    /// Commands go over the HTTP JSON API (/json/state). Live state comes from the
    /// WebSocket at /ws, which WLED pushes on every change made by anything (WLED app,
    /// Node-RED, buttons, other integrations). When the WebSocket can't be used the
    /// connection falls back to polling /json/si.
    /// </summary>
    public class WledConnection : IDisposable
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };

        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _stateLock = new object();
        private Task _loop;
        private long _lastPmt = -1;
        private volatile bool _online;
        private volatile bool _wsConnected;

        public string Key { get; }
        public string Host { get; set; }
        public int PollSeconds { get; set; } = 10;
        public JObject State { get; private set; }
        public JObject Info { get; private set; }
        public Dictionary<int, string> WledPresets { get; private set; } = new Dictionary<int, string>();
        /// <summary>Effect names by effect id, read from /json/eff (reserved slots left out).</summary>
        public Dictionary<int, string> Effects { get; private set; } = new Dictionary<int, string>();
        /// <summary>Palette names by palette id, read from /json/pal.</summary>
        public Dictionary<int, string> Palettes { get; private set; } = new Dictionary<int, string>();
        private string _metaVersion;
        public bool Online => _online;
        public bool WebSocketConnected => _wsConnected;

        /// <summary>Raised with (state, info) whenever new state arrives from any source.</summary>
        public event Action<WledConnection> StateChanged;
        public event Action<WledConnection> PresetsChanged;
        /// <summary>Raised when the effect and palette lists have been (re)loaded.</summary>
        public event Action<WledConnection> MetaChanged;
        public event Action<WledConnection, bool> OnlineChanged;
        public event Action<string> Log;

        public WledConnection(string key, string host)
        {
            Key = key;
            Host = host;
        }

        public string BaseUrl => "http://" + Host;

        public void Start()
        {
            if (_loop == null) _loop = Task.Run(() => RunAsync(_cts.Token));
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _loop?.Wait(2000); } catch { /* shutting down */ }
        }

        // ------------------------------------------------------------------ HTTP

        public static async Task<JObject> GetInfoAsync(string host)
        {
            var s = await Http.GetStringAsync("http://" + host + "/json/info").ConfigureAwait(false);
            return JObject.Parse(s);
        }

        public async Task<JObject> GetAsync(string path)
        {
            var s = await Http.GetStringAsync(BaseUrl + path).ConfigureAwait(false);
            return JObject.Parse(s);
        }

        /// <summary>POSTs to /json/state with v:true so the response carries the new state.</summary>
        public async Task<JObject> PostStateAsync(JObject body)
        {
            var payload = (JObject)body.DeepClone();
            payload["v"] = true;
            var content = new StringContent(payload.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json");
            var resp = await Http.PostAsync(BaseUrl + "/json/state", content).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            JObject result = null;
            try { result = JObject.Parse(text); } catch { /* older firmware answers {"success":true} */ }
            if (result != null && result["seg"] != null) ApplyState(result, null);
            return result;
        }

        public async Task RefreshAsync()
        {
            var si = await GetAsync("/json/si").ConfigureAwait(false);
            ApplyState(si["state"] as JObject, si["info"] as JObject);
        }

        public async Task RefreshPresetsAsync()
        {
            var json = await GetAsync("/presets.json").ConfigureAwait(false);
            var dict = new Dictionary<int, string>();
            foreach (var p in json.Properties())
            {
                if (!int.TryParse(p.Name, out var id) || id <= 0) continue;
                var obj = p.Value as JObject;
                if (obj == null || !obj.HasValues) continue; // slot 0 / empty
                var name = (string)obj["n"];
                dict[id] = string.IsNullOrWhiteSpace(name) ? "Preset " + id : name;
            }
            WledPresets = dict;
            PresetsChanged?.Invoke(this);
        }

        public async Task RefreshMetaAsync()
        {
            Effects = NameList(JArray.Parse(await Http.GetStringAsync(BaseUrl + "/json/eff").ConfigureAwait(false)));
            Palettes = NameList(JArray.Parse(await Http.GetStringAsync(BaseUrl + "/json/pal").ConfigureAwait(false)));
            MetaChanged?.Invoke(this);
        }

        private static Dictionary<int, string> NameList(JArray names)
        {
            var dict = new Dictionary<int, string>();
            for (var i = 0; i < names.Count; i++)
            {
                var n = (string)names[i];
                if (string.IsNullOrWhiteSpace(n) || n == "-" || n == "RSVD") continue; // reserved ids
                dict[i] = n;
            }
            return dict;
        }

        // ------------------------------------------------------------- live loop

        private async Task RunAsync(CancellationToken ct)
        {
            var wsBackoff = TimeSpan.FromSeconds(2);
            DateTime nextWsAttempt = DateTime.MinValue;
            while (!ct.IsCancellationRequested)
            {
                if (DateTime.UtcNow >= nextWsAttempt)
                {
                    var ok = await TryWebSocketAsync(ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) break;
                    // ok == true means we were connected for a while and then dropped: reconnect quickly.
                    wsBackoff = ok ? TSec(2) : TSec(Math.Min(60, wsBackoff.TotalSeconds * 2));
                    nextWsAttempt = DateTime.UtcNow + wsBackoff;
                }

                // Poll while the WebSocket is unavailable.
                try
                {
                    await RefreshAsync().ConfigureAwait(false);
                    SetOnline(true);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
                {
                    if (_online) Log?.Invoke($"{Host}: unreachable ({ex.GetBaseException().Message})");
                    SetOnline(false);
                }

                try { await Task.Delay(TSec(Math.Max(2, PollSeconds)), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        private static TimeSpan TSec(double s) => TimeSpan.FromSeconds(s);

        /// <summary>Returns true if a WebSocket session was established (and later ended).</summary>
        private async Task<bool> TryWebSocketAsync(CancellationToken ct)
        {
            using (var ws = new ClientWebSocket())
            {
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                try
                {
                    using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        connectCts.CancelAfter(TimeSpan.FromSeconds(5));
                        await ws.ConnectAsync(new Uri("ws://" + Host + "/ws"), connectCts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        Log?.Invoke($"{Host}: WebSocket unavailable, polling instead ({ex.GetBaseException().Message})");
                    return false;
                }

                _wsConnected = true;
                Log?.Invoke($"{Host}: WebSocket connected");
                try
                {
                    // Ask for a full state+info message right away.
                    await SendWsAsync(ws, "{\"v\":true}", ct).ConfigureAwait(false);
                    var buffer = new byte[8192];
                    var lastMessage = DateTime.UtcNow;
                    var sendLock = new SemaphoreSlim(1, 1);
                    // WLED only sends on change, so a quiet link is normal. Every 30 s we ask for
                    // state; if nothing at all comes back for 75 s the link is dead and we abort.
                    using (var hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        var heartbeat = Task.Run(async () =>
                        {
                            while (!hbCts.IsCancellationRequested)
                            {
                                await Task.Delay(TimeSpan.FromSeconds(30), hbCts.Token).ConfigureAwait(false);
                                if (DateTime.UtcNow - lastMessage > TimeSpan.FromSeconds(75)) { ws.Abort(); return; }
                                await sendLock.WaitAsync(hbCts.Token).ConfigureAwait(false);
                                try { await SendWsAsync(ws, "{\"v\":true}", hbCts.Token).ConfigureAwait(false); }
                                finally { sendLock.Release(); }
                            }
                        });
                        try
                        {
                            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                            {
                                using (var ms = new MemoryStream())
                                {
                                    WebSocketReceiveResult r;
                                    do
                                    {
                                        r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                                        if (r.MessageType == WebSocketMessageType.Close) return true;
                                        ms.Write(buffer, 0, r.Count);
                                    } while (!r.EndOfMessage);
                                    lastMessage = DateTime.UtcNow;
                                    if (r.MessageType != WebSocketMessageType.Text) continue;
                                    HandleWsMessage(Encoding.UTF8.GetString(ms.ToArray()));
                                }
                            }
                        }
                        finally
                        {
                            hbCts.Cancel();
                            try { heartbeat.Wait(1000); } catch { /* cancelled */ }
                        }
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested) Log?.Invoke($"{Host}: WebSocket dropped ({ex.GetBaseException().Message})");
                    return true;
                }
                finally
                {
                    _wsConnected = false;
                }
            }
        }

        private static Task SendWsAsync(ClientWebSocket ws, string text, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        }

        private void HandleWsMessage(string text)
        {
            JObject msg;
            try { msg = JObject.Parse(text); } catch { return; }
            var state = msg["state"] as JObject;
            if (state == null) return; // e.g. {"success":true} or live LED frames
            SetOnline(true);
            ApplyState(state, msg["info"] as JObject);
        }

        private void ApplyState(JObject state, JObject info)
        {
            if (state == null) return;
            lock (_stateLock)
            {
                State = state;
                if (info != null) Info = info;
            }
            StateChanged?.Invoke(this);

            // Effect and palette lists: load on first contact and again after a firmware change.
            var ver = (string)info?["ver"];
            if (ver != null && ver != Interlocked.Exchange(ref _metaVersion, ver))
            {
                Task.Run(async () =>
                {
                    try { await RefreshMetaAsync().ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        _metaVersion = null; // try again on the next state message
                        Log?.Invoke($"{Host}: could not read effect list ({ex.GetBaseException().Message})");
                    }
                });
            }

            var pmt = (long?)info?["fs"]?["pmt"];
            if (pmt.HasValue && pmt.Value != Interlocked.Exchange(ref _lastPmt, pmt.Value))
            {
                // presets.json changed (or first contact): reload the slot names.
                Task.Run(async () =>
                {
                    try { await RefreshPresetsAsync().ConfigureAwait(false); }
                    catch (Exception ex) { Log?.Invoke($"{Host}: could not read presets.json ({ex.GetBaseException().Message})"); }
                });
            }
        }

        private void SetOnline(bool online)
        {
            if (_online == online) return;
            _online = online;
            OnlineChanged?.Invoke(this, online);
        }

        /// <summary>Segment ids currently present on the controller.</summary>
        public List<int> CurrentSegmentIds()
        {
            lock (_stateLock)
            {
                var segs = State?["seg"] as JArray;
                if (segs == null) return new List<int>();
                return segs.OfType<JObject>().Select(s => (int?)s["id"] ?? -1).Where(i => i >= 0).ToList();
            }
        }
    }
}
