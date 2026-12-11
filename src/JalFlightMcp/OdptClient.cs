using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace JalFlightMcp;

/// <summary>空港マスタの 1 件。Code は IATA の 3 レターコード（例: HND）。</summary>
public sealed record Airport(string Code, string NameJa, string? NameEn, IReadOnlyList<string> Terminals);

/// <summary>
/// 公共交通オープンデータセンター（ODPT）の API v4 を呼ぶクライアント。アクセストークンは環境変数 ODPT_ACCESS_TOKEN から読む。
/// 日本航空のデータは odpt:operator=odpt.Operator:JAL で絞って取得する。
/// </summary>
public sealed class OdptClient(IHttpClientFactory httpClientFactory, ILogger<OdptClient> logger)
{
    public const string HttpClientName = "odpt";
    public const string BaseUrl = "https://api.odpt.org/api/v4/";
    public const string TokenVariable = "ODPT_ACCESS_TOKEN";
    public const string JalOperator = "odpt.Operator:JAL";

    private static readonly TimeZoneInfo Jst = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    // マスタ（空港・ターミナル・運行状況・事業者）はめったに変わらないので 1 日、時刻表は 1 時間覚えておく。
    // リアルタイムの出発・到着情報は数分ごとに変わるので覚えない。
    private static readonly TimeSpan MasterTtl = TimeSpan.FromDays(1);
    private static readonly TimeSpan ScheduleTtl = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, Task<JsonElement> Value)> _cache = new();

    public static DateTime NowJst() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Jst).DateTime;

    // ---- リアルタイム情報 ----

    /// <summary>当日のリアルタイム出発情報。filters は odpt:departureAirport などの絞り込み。</summary>
    public Task<JsonElement> DeparturesAsync(IEnumerable<(string, string)> filters, CancellationToken ct) =>
        GetAsync("odpt:FlightInformationDeparture", filters.Prepend(("odpt:operator", JalOperator)), ct);

    /// <summary>当日のリアルタイム到着情報。filters は odpt:arrivalAirport などの絞り込み。</summary>
    public Task<JsonElement> ArrivalsAsync(IEnumerable<(string, string)> filters, CancellationToken ct) =>
        GetAsync("odpt:FlightInformationArrival", filters.Prepend(("odpt:operator", JalOperator)), ct);

    // ---- 時刻表 ----

    /// <summary>
    /// 出発空港・到着空港・曜日のフライト時刻表。1 回の応答は最大 1000 件で打ち切られるので、必ず空港と曜日で絞る。
    /// </summary>
    public Task<JsonElement> ScheduleAsync(string originCode, string destinationCode, DayOfWeek day, CancellationToken ct) =>
        CachedAsync($"schedule:{originCode}:{destinationCode}:{day}", ScheduleTtl, ct, () => GetAsync("odpt:FlightSchedule",
        [
            ("odpt:operator", JalOperator),
            ("odpt:originAirport", "odpt.Airport:" + originCode),
            ("odpt:destinationAirport", "odpt.Airport:" + destinationCode),
            ("odpt:calendar", "odpt.Calendar:" + day),
        ], CancellationToken.None));

    // ---- マスタ ----

    public async Task<IReadOnlyList<Airport>> AirportsAsync(CancellationToken ct)
    {
        var json = await CachedAsync("airport", MasterTtl, ct, () => GetAsync("odpt:Airport", [], CancellationToken.None));
        return json.EnumerateArray()
            .Select(a => new Airport(
                Json.Code(Json.Str(a, "owl:sameAs")) ?? "",
                Json.Lang(a, "odpt:airportTitle", "ja") ?? Json.Str(a, "dc:title") ?? "",
                Json.Lang(a, "odpt:airportTitle", "en"),
                Json.Strs(a, "odpt:airportTerminal")))
            .Where(a => a.Code.Length > 0)
            .ToList();
    }

    /// <summary>odpt.AirportTerminal:HND.Terminal2 → 第2ターミナル のような日本語名。</summary>
    public Task<IReadOnlyDictionary<string, string>> TerminalTitlesAsync(CancellationToken ct) =>
        TitlesAsync("odpt:AirportTerminal", "odpt:airportTerminalTitle", ct);

    /// <summary>odpt.FlightStatus:Delayed → 遅延 のような日本語名。</summary>
    public Task<IReadOnlyDictionary<string, string>> FlightStatusTitlesAsync(CancellationToken ct) =>
        TitlesAsync("odpt:FlightStatus", "odpt:flightStatusTitle", ct);

    /// <summary>odpt.Operator:JTA → 日本トランスオーシャン航空 のような日本語名（時刻表の運航会社に使う）。</summary>
    public Task<IReadOnlyDictionary<string, string>> OperatorTitlesAsync(CancellationToken ct) =>
        TitlesAsync("odpt:Operator", "odpt:operatorTitle", ct);

    private async Task<IReadOnlyDictionary<string, string>> TitlesAsync(string type, string titleProperty, CancellationToken ct)
    {
        var json = await CachedAsync(type, MasterTtl, ct, () => GetAsync(type, [], CancellationToken.None));
        var titles = new Dictionary<string, string>();
        foreach (var item in json.EnumerateArray())
        {
            if (Json.Str(item, "owl:sameAs") is { } id && (Json.Lang(item, titleProperty, "ja") ?? Json.Str(item, "dc:title")) is { } title)
                titles[id] = title;
        }
        return titles;
    }

    /// <summary>
    /// 結果を ttl のあいだ覚えておく。取得はほかの呼び出しと共有するので、factory には呼び出し元の ct を渡さず、待つ側だけを ct で止める。
    /// </summary>
    private Task<JsonElement> CachedAsync(string key, TimeSpan ttl, CancellationToken ct, Func<Task<JsonElement>> factory)
    {
        var now = DateTimeOffset.UtcNow;
        var entry = _cache.AddOrUpdate(key,
            _ => (now + ttl, factory()),
            (_, old) => old.Expires > now && !old.Value.IsFaulted && !old.Value.IsCanceled ? old : (now + ttl, factory()));
        return entry.Value.WaitAsync(ct);
    }

    // ---- 共通 ----

    private async Task<JsonElement> GetAsync(string type, IEnumerable<(string Key, string Value)> filters, CancellationToken ct)
    {
        var token = Environment.GetEnvironmentVariable(TokenVariable);
        if (string.IsNullOrWhiteSpace(token))
            throw new McpException($"ODPT のアクセストークンが設定されていません。https://developer.odpt.org/ でユーザー登録して発行したトークンを、環境変数 {TokenVariable} に入れて MCP サーバーを起動してください。");

        var query = new StringBuilder();
        // 名前のコロンも %3A にして送る（acl%3AconsumerKey）。コロン付きのパラメーター名を扱えない実行環境があるため。ODPT はどちらでも受け付ける
        foreach (var (k, v) in filters.Append(("acl:consumerKey", token.Trim())))
            query.Append(query.Length == 0 ? '?' : '&').Append(Uri.EscapeDataString(k)).Append('=').Append(Uri.EscapeDataString(v));

        var http = httpClientFactory.CreateClient(HttpClientName);
        logger.LogInformation("GET {Type}", type);
        // 「odpt:Airport」のままだと odpt: がスキームと解釈されるので、./ を付けて相対パスにする
        using var response = await http.GetAsync("./" + type + query, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        // エラーのときは本文が JSON ではなく「Invalid acl:consumerKey.」のような文になる
        if (!response.IsSuccessStatusCode)
        {
            var detail = body.Length > 200 ? body[..200] : body;
            throw new McpException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    $"ODPT API がアクセストークンを受け付けませんでした（HTTP {(int)response.StatusCode}: {detail.Trim()}）。環境変数 {TokenVariable} を確認してください。",
                HttpStatusCode.TooManyRequests => "ODPT API の呼び出し回数の上限に達しました。しばらく待ってから試してください。",
                _ => $"ODPT API がエラーを返しました（HTTP {(int)response.StatusCode}: {detail.Trim()}）。",
            });
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException();
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new McpException("ODPT API の応答を読めませんでした。");
        }
    }
}

/// <summary>ODPT の JSON-LD を読む補助関数。項目はないことが多いので、ないときは null や空を返す。</summary>
public static class Json
{
    public static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    /// <summary>文字列 1 つでも配列でも、文字列の並びとして読む。</summary>
    public static IReadOnlyList<string> Strs(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return [];
        return v.ValueKind switch
        {
            JsonValueKind.String => [v.GetString()!],
            JsonValueKind.Array => v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList(),
            _ => [],
        };
    }

    /// <summary>{"ja": "...", "en": "..."} の多言語の値から 1 つの言語を取り出す。</summary>
    public static string? Lang(JsonElement e, string name, string lang) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? Str(v, lang) : null;

    public static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    /// <summary>odpt.Airport:HND → HND のように、コロンより後ろの識別子を取り出す。</summary>
    public static string? Code(string? id) => id is null ? null : id[(id.IndexOf(':') + 1)..];
}
