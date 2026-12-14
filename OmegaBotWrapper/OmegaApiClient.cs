using System.Diagnostics;
using Newtonsoft.Json;
using OmegaBotWrapper.Struct;
using OmegaBotWrapper.States;

namespace OmegaBotWrapper
{
    /// <summary>
    /// Typed HTTP client for the Omega bot API. Centralizes all endpoint calls and owns the HttpClient lifetime.
    /// </summary>
    public class OmegaApiClient
    {
        private readonly HttpClient _http;
        private readonly string _baseUrl;

        public static readonly OmegaApiClient Default = new();

        /// <summary>
        /// Replaces Default for the current thread / async flow (the play search runs a brain against its own engine duel:
        /// its API answers must come from there, not from the server).
        /// </summary>
        public static readonly AsyncLocal<OmegaApiClient?> Override = new();

        /// <summary>The client static calls use: the override when one is set, else Default.</summary>
        public static OmegaApiClient Current => Override.Value ?? Default;

        public OmegaApiClient(string baseUrl = Const.BASE_API, TimeSpan? timeout = null)
        {
            _baseUrl = baseUrl.TrimEnd('/');
            _http = new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(5) };
        }

        // Requests sent, for the decision timings: Omega answers one at a time, a few frames apart.
        private int _requests;

        /// <summary>Requests this client has sent.</summary>
        public int RequestCount => Volatile.Read(ref _requests);

        private static readonly string[] Kinds = { "hand", "field", "pile", "extra", "their", "view", "list", "other" };
        // (A fixed size: a client is built by an earlier static field, before Kinds is set.)
        private readonly int[] _byKind = new int[8];

        private static int KindOf(string path)
        {
            if (path.StartsWith("/bot-field-card-info/", StringComparison.Ordinal))
            {
                var part = path.Split('/'); // /name/bot/controller/location/sequence
                if (part.Length < 6)
                    return 7;
                return part[3] == "1" ? 4 : part[4] switch { "2" => 0, "4" or "8" => 1, "64" => 3, _ => 2 };
            }
            if (path.StartsWith("/field-card-info/", StringComparison.Ordinal))
                return 5;
            return path.StartsWith("/bot-field-info/", StringComparison.Ordinal) || path.StartsWith("/field-info", StringComparison.Ordinal) ? 6 : 7;
        }

        /// <summary>Requests since the last call, by kind (the decision timings): our hand, field, piles and Extra Deck, their cards,
        /// the player's view of cards, the two field lists, the rest.</summary>
        public string TakeRequestKinds() =>
            string.Join(',', Kinds.Select((kind, i) => (kind, n: Interlocked.Exchange(ref _byKind[i], 0))).Where(k => k.n > 0).Select(k => $"{k.kind}:{k.n}"));

        // Evidence only (2026-12-14): how long a request takes with 1, 2, 3, 4+ others in flight, to see whether Omega answers
        // overlapping requests faster than the same number one after another. Nothing depends on it.
        private int _inFlight;
        private readonly long[] _flightTicks = new long[4], _flightCount = new long[4];

        /// <summary>Request time by requests in flight when each was sent, since the last call ("1 in flight: n=12 avg 31 ms; ...").</summary>
        public string TakeLatencyByInFlight()
        {
            var parts = new List<string>();
            for (int i = 0; i < 4; i++)
            {
                long n = Interlocked.Exchange(ref _flightCount[i], 0), ticks = Interlocked.Exchange(ref _flightTicks[i], 0);
                if (n > 0)
                    parts.Add($"{(i < 3 ? (i + 1).ToString() : "4+")} in flight: n={n} avg {Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds / n:0.0} ms");
            }
            return string.Join("; ", parts);
        }

        private async Task<string> GetStringAsync(string path, CancellationToken ct, bool retryOnTimeout)
        {
            Interlocked.Increment(ref _requests);
            Interlocked.Increment(ref _byKind[KindOf(path)]);
            string url = $"{_baseUrl}{path}";
            for (int attempt = 0; ; attempt++)
            {
                int flying = Interlocked.Increment(ref _inFlight);
                long began = Stopwatch.GetTimestamp();
                try
                {
                    string body = await _http.GetStringAsync(url, ct);
                    int bucket = Math.Min(flying, 4) - 1;
                    Interlocked.Add(ref _flightTicks[bucket], Stopwatch.GetTimestamp() - began);
                    Interlocked.Increment(ref _flightCount[bucket]);
                    return body;
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && ex.InnerException is TimeoutException)
                {
                    if (retryOnTimeout && attempt == 0)
                        continue;

                    string endpoint = path.Split('/', 3)[1];
                    throw new TimeoutException($"YGO Omega did not respond to /{endpoint} within {_http.Timeout.TotalSeconds:g} seconds.", ex);
                }
                finally { Interlocked.Decrement(ref _inFlight); }
            }
        }

        private async Task<T> GetAsync<T>(string path, CancellationToken ct, bool retryOnTimeout = true)
        {
            string json = await GetStringAsync(path, ct, retryOnTimeout);
            return Decode<T>(json);
        }

        internal static T Decode<T>(string json)
        {
            using StringReader sr = new(json);
            using JsonTextReader jr = new(sr);
            // The prompt, field and card requests can complete together. Each has its own reader and serializer.
            return new JsonSerializer().Deserialize<T>(jr)!;
        }

        public Task<BotList> GetBotList(CancellationToken ct = default) =>
            GetAsync<BotList>("/bot-list", ct);

        public Task<BotGeneralState> GetBotState(int botId, CancellationToken ct = default) =>
            GetAsync<BotGeneralState>($"/get-bot-state/{botId}", ct);

        public virtual Task<BotStateHeader> GetBotStateHeader(int botId, CancellationToken ct = default) =>
            GetAsync<BotStateHeader>($"/get-bot-state-header/{botId}", ct);

        public virtual Task<T> GetBotStateAs<T>(int botId, CancellationToken ct = default) =>
            GetAsync<T>($"/get-bot-state/{botId}", ct);

        internal Task<string> ReadPromptJsonAsync(int botId, CancellationToken ct) =>
            GetStringAsync($"/get-bot-state/{botId}", ct, retryOnTimeout: true);

        // These GET endpoints change duel state. Omega may have acted before its reply timed out.
        public async Task<bool> SetBotData(int botId, string deckName, string deckHashSafe, CancellationToken ct = default)
        {
            var result = await GetAsync<ResponseReason>($"/set-bot-data/{botId}/{deckName}/{deckHashSafe}", ct, retryOnTimeout: false);
            return result.Code == 200;
        }

        public async Task<bool> SendBotResponse(int botId, string packetBase64Safe, CancellationToken ct = default)
        {
            var result = await GetAsync<ResponseReason>($"/set-bot-response/{botId}/{packetBase64Safe}", ct, retryOnTimeout: false);
            return result.Code == 200;
        }

        private sealed class DuelLogReply
        {
            public string? Log = null;
        }

        /// <summary>Omega's record of the duel so far (see OmegaDuelLog), or null outside a duel.</summary>
        public async Task<string?> GetDuelLog(CancellationToken ct = default) =>
            (await GetAsync<DuelLogReply>("/get-duel-log", ct)).Log;

        public virtual Task<FieldInfo> GetBotFieldInfo(int botId, CancellationToken ct = default) =>
            GetAsync<FieldInfo>($"/bot-field-info/{botId}", ct);

        public virtual Task<FieldInfo> GetPlayerFieldInfo(CancellationToken ct = default) =>
            GetAsync<FieldInfo>("/field-info", ct);

        public virtual Task<DynamicCard> GetPlayerFieldCardInfo(int controller, int location, int sequence, CancellationToken ct = default) =>
            GetAsync<DynamicCard>($"/field-card-info/{controller}/{location}/{sequence}", ct);

        public virtual Task<DynamicCard> GetBotFieldCardInfo(int botId, int controller, int location, int sequence, CancellationToken ct = default) =>
            GetAsync<DynamicCard>($"/bot-field-card-info/{botId}/{controller}/{location}/{sequence}", ct);

        public Task<DeckData> GetPlayerDeck(CancellationToken ct = default) =>
            GetAsync<DeckData>("/current-deck", ct);

        public virtual Task<DBCardList> GetMatchingCards(int[]? filters = null, CancellationToken ct = default)
        {
            string path = "/card-list";
            if (filters != null && filters.Length > 0)
                path += $"/{string.Join(",", filters)}";
            return GetAsync<DBCardList>(path, ct);
        }

        public Task<string> RematchDuel(CancellationToken ct = default) =>
            GetStringAsync("/rematch-duel", ct, retryOnTimeout: false);
    }
}
