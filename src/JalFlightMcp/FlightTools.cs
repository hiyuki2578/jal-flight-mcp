using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace JalFlightMcp;

/// <summary>日本航空（JAL）グループの発着状況・フライト時刻表・空港を調べるツール。</summary>
[McpServerToolType]
public sealed partial class FlightTools(OdptClient client)
{
    // 空港マスタの名前に含まれない、よく使う呼び方
    private static readonly Dictionary<string, string[]> AirportAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["東京"] = ["HND", "NRT"],
        ["Tokyo"] = ["HND", "NRT"],
        ["沖縄"] = ["OKA"],
        ["関空"] = ["KIX"],
        ["セントレア"] = ["NGO"],
    };

    private const string AirportHint = "空港名（例: 羽田、新千歳、那覇）か IATA コード（例: HND）";

    [McpServerTool(Name = "search_airports", ReadOnly = true, Idempotent = true)]
    [Description("""
        空港名または IATA コードから空港を探す。ほかのツールの空港の指定に迷ったときに使う。
        返した code（例: HND）は、ほかのツールの airport / from / to にそのまま使える。
        """)]
    public async Task<object> SearchAirports(
        [Description("空港名の一部か IATA コード（例: 千歳、大阪、Honolulu、OKA）")] string query,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new McpException("query に空港名か IATA コードを指定してください。");
        var airports = await client.AirportsAsync(ct);
        var terminals = await client.TerminalTitlesAsync(ct);
        var matches = MatchAirports(airports, query);
        return new
        {
            airports = matches.Take(20).Select(a => new
            {
                code = a.Code,
                name = a.NameJa,
                name_en = a.NameEn,
                terminals = a.Terminals.Count > 0 ? a.Terminals.Select(t => terminals.GetValueOrDefault(t, Json.Code(t)!)).ToList() : null,
            }).ToList(),
            note = matches.Count == 0 ? "見つかりませんでした。別の呼び方（都市名、英語名、IATA コード）で試してください。" : null,
        };
    }

    [McpServerTool(Name = "get_flight_status", ReadOnly = true, Idempotent = true)]
    [Description("""
        JAL グループの便名から、今日の運航状況（定刻・予定・実際の出発/到着時刻、遅延・欠航、ターミナル、搭乗口、案内文）を調べる。
        「乗る便は遅れてる？」「何番ゲートから出る？」のようなときに使う。
        今日の便だけが対象。国内線と国際線の両方を扱うが、分かるのは日本の空港での発着だけ（海外の空港での出発・到着は載らない）。
        便名は JAL・J-AIR・日本エアコミューターなどが JL、日本トランスオーシャン航空・琉球エアーコミューターが NU、ジップエアが ZG。
        """)]
    public async Task<object> GetFlightStatus(
        [Description("便名（JL・NU・ZG と数字。数字だけなら JL を補い、数字は 3 桁にそろえる）")] string flight_number,
        CancellationToken ct = default)
    {
        var number = NormalizeFlightNumber(flight_number);
        var filter = new[] { ("odpt:flightNumber", number) };
        var departuresTask = client.DeparturesAsync(filter, ct);
        var arrivalsTask = client.ArrivalsAsync(filter, ct);
        var (departures, arrivals) = (await departuresTask, await arrivalsTask);
        var names = await NamesAsync(ct);

        // 出発情報と到着情報を、出発空港・到着空港の組で 1 区間にまとめる
        var legs = new Dictionary<(string?, string?), (JsonElement? Dep, JsonElement? Arr)>();
        foreach (var d in departures.EnumerateArray())
        {
            var key = (Json.Str(d, "odpt:departureAirport"), Json.Str(d, "odpt:destinationAirport"));
            legs[key] = (d, legs.GetValueOrDefault(key).Arr);
        }
        foreach (var a in arrivals.EnumerateArray())
        {
            var key = (Json.Str(a, "odpt:originAirport"), Json.Str(a, "odpt:arrivalAirport"));
            legs[key] = (legs.GetValueOrDefault(key).Dep, a);
        }

        return new
        {
            flight_number = number,
            legs = legs.Select(leg =>
            {
                var (dep, arr) = leg.Value;
                return new
                {
                    from = names.Airport(leg.Key.Item1),
                    to = names.Airport(leg.Key.Item2),
                    aircraft_type = Json.Str(dep ?? arr!.Value, "odpt:aircraftType"),
                    departure = dep is { } d ? new
                    {
                        scheduled = Json.Str(d, "odpt:scheduledDepartureTime"),
                        estimated = Json.Str(d, "odpt:estimatedDepartureTime"),
                        actual = Json.Str(d, "odpt:actualDepartureTime"),
                        status = names.Status(Json.Str(d, "odpt:flightStatus")),
                        terminal = names.Terminal(Json.Str(d, "odpt:departureAirportTerminal")),
                        gate = Json.Str(d, "odpt:departureGate"),
                        notice = Notice(d),
                    } : null,
                    arrival = arr is { } a ? new
                    {
                        scheduled = Json.Str(a, "odpt:scheduledArrivalTime"),
                        estimated = Json.Str(a, "odpt:estimatedArrivalTime"),
                        actual = Json.Str(a, "odpt:actualArrivalTime"),
                        status = names.Status(Json.Str(a, "odpt:flightStatus")),
                        terminal = names.Terminal(Json.Str(a, "odpt:arrivalAirportTerminal")),
                        gate = Json.Str(a, "odpt:arrivalGate"),
                        notice = Notice(a),
                    } : null,
                };
            }).OrderBy(l => l.departure?.scheduled ?? l.arrival?.scheduled, StringComparer.Ordinal).ToList(),
            updated_at = UpdatedAt(departures, arrivals),
            note = legs.Count == 0
                ? $"{number} は今日の JAL グループの運航情報にありません。便名を確かめるか、明日以降の国内線なら search_flight_schedule で時刻を調べてください。"
                : null,
        };
    }

    [McpServerTool(Name = "list_departures", ReadOnly = true, Idempotent = true)]
    [Description("""
        日本の空港の今日の JAL グループの出発便（国内線・国際線）を、空港の出発案内板のように定刻順で一覧する。予定・実際の出発時刻、状況（出発済み・遅延・欠航など）、ターミナル、搭乗口が分かる。
        「羽田から札幌行きの次の便は？」「成田発の国際線で遅れているのは？」のようなときに使う。
        """)]
    public async Task<object> ListDepartures(
        [Description($"出発する{AirportHint}。「東京」なら羽田と成田の両方")] string airport,
        [Description("行き先の空港で絞る（任意）")] string? destination = null,
        [Description("この時刻（HH:mm、定刻）以降の便。省略時は今から 30 分前以降")] string? from_time = null,
        [Description("この時刻（HH:mm、定刻）までの便（任意）")] string? to_time = null,
        [Description("欠航・遅延など、平常どおりでない便だけにする")] bool irregular_only = false,
        [Description("返す件数 (1〜100)。既定 30")] int limit = 30,
        CancellationToken ct = default) =>
        await ListBoardAsync(departure: true, airport, destination, from_time, to_time, irregular_only, limit, ct);

    [McpServerTool(Name = "list_arrivals", ReadOnly = true, Idempotent = true)]
    [Description("""
        日本の空港の今日の JAL グループの到着便（国内線・国際線）を、空港の到着案内板のように定刻順で一覧する。予定・実際の到着時刻、状況、ターミナルが分かる。
        「那覇に着く便で遅れているのは？」「ホノルルからの便は何時に成田に着く？」のようなときに使う。
        """)]
    public async Task<object> ListArrivals(
        [Description($"到着する{AirportHint}。「東京」なら羽田と成田の両方")] string airport,
        [Description("出発地の空港で絞る（任意）")] string? origin = null,
        [Description("この時刻（HH:mm、定刻）以降の便。省略時は今から 30 分前以降")] string? from_time = null,
        [Description("この時刻（HH:mm、定刻）までの便（任意）")] string? to_time = null,
        [Description("欠航・遅延など、平常どおりでない便だけにする")] bool irregular_only = false,
        [Description("返す件数 (1〜100)。既定 30")] int limit = 30,
        CancellationToken ct = default) =>
        await ListBoardAsync(departure: false, airport, origin, from_time, to_time, irregular_only, limit, ct);

    [McpServerTool(Name = "search_flight_schedule", ReadOnly = true, Idempotent = true)]
    [Description("""
        2 つの空港の間の JAL グループの国内線のフライト時刻表を、指定した日の分だけ出発時刻順に返す。便名、運航会社、出発・到着時刻、機材、備考（期間による時刻の違いなど）が分かる。
        「来週金曜の羽田→福岡の最終便は？」「伊丹から那覇へ朝に出る便」のようなときに使う。今日の遅れや欠航は list_departures / get_flight_status で調べる。
        日本トランスオーシャン航空・琉球エアーコミューターの運航便も含む。国際線の時刻表はデータがないので調べられない。
        """)]
    public async Task<object> SearchFlightSchedule(
        [Description($"出発する{AirportHint}。「東京」なら羽田と成田の両方")] string from,
        [Description($"到着する{AirportHint}")] string to,
        [Description("搭乗日（yyyy-MM-dd）。省略時は今日")] string? date = null,
        [Description("この時刻（HH:mm）以降に出発する便（任意）")] string? from_time = null,
        [Description("この時刻（HH:mm）までに出発する便（任意）")] string? to_time = null,
        CancellationToken ct = default)
    {
        var day = date is null ? OdptClient.NowJst().Date
            : DateTime.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d
            : throw new McpException("date は yyyy-MM-dd の形で指定してください（例: 2026-11-03）。");
        var start = ParseTime(from_time, nameof(from_time));
        var end = ParseTime(to_time, nameof(to_time));

        var airports = await client.AirportsAsync(ct);
        var origins = ResolveAirports(airports, from, nameof(from));
        var destinations = ResolveAirports(airports, to, nameof(to));
        var pairs = origins.SelectMany(o => destinations.Where(t => t.Code != o.Code).Select(t => (o, t))).ToList();
        if (pairs.Count == 0) throw new McpException("from と to に同じ空港が指定されています。");

        var schedules = await Task.WhenAll(pairs.Select(p => client.ScheduleAsync(p.o.Code, p.t.Code, day.DayOfWeek, ct)));
        var names = await NamesAsync(ct);

        DateTime? lastValid = null;
        var flights = pairs.Zip(schedules).SelectMany(x => x.Second.EnumerateArray()
            .SelectMany(s => Json.Items(s, "odpt:flightScheduleObject"))
            .Select(f => (x.First.o, x.First.t, f))).Where(x =>
            {
                var (validFrom, validTo) = (ParseDate(Json.Str(x.f, "odpt:isValidFrom")), ParseDate(Json.Str(x.f, "odpt:isValidTo")));
                if (validTo is { } v && (lastValid is null || v > lastValid)) lastValid = v;
                return (validFrom is null || validFrom <= day) && (validTo is null || day <= validTo);
            })
            .Select(x =>
            {
                var originOffset = Json.Int(x.f, "odpt:originDayDifference") ?? 0;
                var departure = Json.Str(x.f, "odpt:originTime");
                return new
                {
                    sort = (originOffset, departure ?? ""),
                    flight = new
                    {
                        flight_numbers = Json.Strs(x.f, "odpt:flightNumber"),
                        operated_by = names.Operator(Json.Str(x.f, "odpt:airline")),
                        from = $"{x.o.NameJa} ({x.o.Code})",
                        to = $"{x.t.NameJa} ({x.t.Code})",
                        departure,
                        departure_day_offset = originOffset == 0 ? (int?)null : originOffset,
                        arrival = Json.Str(x.f, "odpt:destinationTime"),
                        arrival_day_offset = Json.Int(x.f, "odpt:destinationDayDifference") is { } a && a != originOffset ? a - originOffset : (int?)null,
                        aircraft_type = Json.Str(x.f, "odpt:aircraftType"),
                        remarks = Json.Lang(x.f, "odpt:note", "ja"),
                    },
                };
            })
            .Where(x => x.sort.originOffset > 0 || InWindow(x.sort.Item2, start, end))
            .OrderBy(x => x.sort.originOffset).ThenBy(x => x.sort.Item2, StringComparer.Ordinal)
            .Select(x => x.flight)
            .ToList();

        return new
        {
            date = day.ToString("yyyy-MM-dd (ddd)", CultureInfo.GetCultureInfo("ja-JP")),
            flights,
            note = flights.Count > 0
                ? "remarks は JAL の時刻表の備考（例:「12/1-1/4・5分遅着」はその期間だけ到着が 5 分遅い）。時刻はすべて日本時間。"
                : lastValid is { } last && day > last
                    ? $"時刻表のデータは {last:yyyy-MM-dd} までです。それより先の日の便はまだ載っていません。"
                    : "この区間・日付の JAL グループの国内線は見つかりませんでした（直行便がない区間か、国際線かもしれません）。",
        };
    }

    // ---- 共通 ----

    private async Task<object> ListBoardAsync(
        bool departure, string airport, string? other, string? fromTime, string? toTime, bool irregularOnly, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 100) throw new McpException("limit は 1〜100 で指定してください。");
        var start = fromTime is null ? OdptClient.NowJst().AddMinutes(-30).ToString("HH:mm") : ParseTime(fromTime, "from_time");
        var end = ParseTime(toTime, "to_time");
        // 0 時をまたいだ既定の開始時刻は、当日の始まりからにする
        if (fromTime is null && OdptClient.NowJst().Hour == 0) start = null;

        var airports = await client.AirportsAsync(ct);
        var here = ResolveAirports(airports, airport, nameof(airport));
        var others = other is null ? null : ResolveAirports(airports, other, departure ? "destination" : "origin").Select(a => "odpt.Airport:" + a.Code).ToHashSet();

        var (hereProperty, otherProperty, prefix) = departure
            ? ("odpt:departureAirport", "odpt:destinationAirport", "Departure")
            : ("odpt:arrivalAirport", "odpt:originAirport", "Arrival");
        var results = await Task.WhenAll(here.Select(a =>
        {
            var filter = new[] { (hereProperty, "odpt.Airport:" + a.Code) };
            return departure ? client.DeparturesAsync(filter, ct) : client.ArrivalsAsync(filter, ct);
        }));
        var names = await NamesAsync(ct);

        var flights = results.SelectMany(r => r.EnumerateArray())
            .Where(f => others is null || others.Contains(Json.Str(f, otherProperty) ?? ""))
            .Where(f => InWindow(Json.Str(f, $"odpt:scheduled{prefix}Time"), start, end))
            .Where(f => !irregularOnly || IsIrregular(f, prefix))
            .OrderBy(f => Json.Str(f, $"odpt:scheduled{prefix}Time"), StringComparer.Ordinal)
            .ToList();

        return new
        {
            airport = string.Join("・", here.Select(a => $"{a.NameJa} ({a.Code})")),
            flights = flights.Take(limit).Select(f => new
            {
                flight_number = string.Join("/", Json.Strs(f, "odpt:flightNumber")),
                from = here.Count > 1 || !departure ? names.Airport(Json.Str(f, departure ? hereProperty : otherProperty)) : null,
                to = here.Count > 1 || departure ? names.Airport(Json.Str(f, departure ? otherProperty : hereProperty)) : null,
                scheduled = Json.Str(f, $"odpt:scheduled{prefix}Time"),
                estimated = Json.Str(f, $"odpt:estimated{prefix}Time"),
                actual = Json.Str(f, $"odpt:actual{prefix}Time"),
                status = names.Status(Json.Str(f, "odpt:flightStatus")),
                terminal = names.Terminal(Json.Str(f, departure ? "odpt:departureAirportTerminal" : "odpt:arrivalAirportTerminal")),
                gate = Json.Str(f, departure ? "odpt:departureGate" : "odpt:arrivalGate"),
                aircraft_type = Json.Str(f, "odpt:aircraftType"),
                notice = Notice(f),
            }).ToList(),
            total = flights.Count,
            updated_at = UpdatedAt(results),
            note = flights.Count > limit ? $"{flights.Count} 便のうち先頭 {limit} 便です。from_time をずらすか limit を増やしてください。"
                : flights.Count == 0 ? "条件に合う今日の JAL グループの便はありません。時刻の範囲を広げるか、明日以降なら search_flight_schedule を使ってください。"
                : null,
        };
    }

    /// <summary>欠航・遅延・案内文つきなど、平常どおりでない便。</summary>
    private static bool IsIrregular(JsonElement f, string prefix)
    {
        var status = Json.Code(Json.Str(f, "odpt:flightStatus"));
        if (status is "Cancelled" or "Delayed" or "Diverted" or "DestinationChanged" or "Indefinite" or "WeatherCheck" or "BadWeather" or "PostponedTomorrow" or "LateArrival" or "NewTime")
            return true;
        if (Json.Lang(f, "odpt:flightInformationSummary", "ja") is not null) return true;
        var scheduled = Json.Str(f, $"odpt:scheduled{prefix}Time");
        var latest = Json.Str(f, $"odpt:actual{prefix}Time") ?? Json.Str(f, $"odpt:estimated{prefix}Time");
        return scheduled is not null && latest is not null && string.CompareOrdinal(latest, scheduled) > 0;
    }

    private static string? Notice(JsonElement f)
    {
        var summary = Json.Lang(f, "odpt:flightInformationSummary", "ja");
        var text = Json.Lang(f, "odpt:flightInformationText", "ja");
        return (summary, text) switch
        {
            (null, null) => null,
            (null, _) => text,
            (_, null) => summary,
            _ => $"{summary}: {text}",
        };
    }

    private static string? UpdatedAt(params JsonElement[] results) =>
        results.SelectMany(r => r.EnumerateArray()).Select(f => Json.Str(f, "dc:date")).Where(d => d is not null).Max(StringComparer.Ordinal);

    private static bool InWindow(string? time, string? start, string? end) =>
        time is null || ((start is null || string.CompareOrdinal(time, start) >= 0) && (end is null || string.CompareOrdinal(time, end) <= 0));

    private static string? ParseTime(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return TimeOnly.TryParseExact(value.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? t.ToString("HH:mm", CultureInfo.InvariantCulture)
            : throw new McpException($"{name} は HH:mm の形で指定してください（例: 18:30）。");
    }

    private static DateTime? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.Date : null;

    /// <summary>
    /// 便名を ODPT の書式（航空会社コード + 数字 3 桁以上）にそろえる。小文字や空白、数字の前の余分な 0 を受け付け、
    /// 数字だけなら JL を補い、2 桁以下の数字は 0 で 3 桁に埋める。
    /// </summary>
    internal static string NormalizeFlightNumber(string value)
    {
        var s = value.Replace(" ", "").Replace("　", "").ToUpperInvariant();
        // 便名は ICAO の 3 レター（JAL）で書かれることもあるので、IATA の JL に直す
        if (s.StartsWith("JAL", StringComparison.Ordinal)) s = "JL" + s[3..];
        var m = FlightNumberPattern().Match(s);
        if (!m.Success) throw new McpException("flight_number は「JL・NU・ZG と数字」か数字だけの便名で指定してください。");
        var airline = m.Groups[1].Success ? m.Groups[1].Value : "JL";
        var digits = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        return $"{airline}{digits:000}";
    }

    // 航空会社コードは英字を 1 文字以上含む 2 文字（JL、NU など）。数字だけの 4 桁の便名を、先頭 2 桁の航空会社コードと残り 2 桁の数字に分けて読まないようにする
    [GeneratedRegex(@"^([A-Z]{2}|[A-Z]\d|\d[A-Z])?(\d{1,4})$")]
    private static partial Regex FlightNumberPattern();

    private static List<Airport> MatchAirports(IReadOnlyList<Airport> airports, string query)
    {
        var q = query.Trim().Replace("（", "(").Replace("）", ")");
        if (AirportAliases.TryGetValue(q, out var codes))
            return airports.Where(a => codes.Contains(a.Code)).ToList();
        var byCode = airports.Where(a => a.Code.Equals(q, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byCode.Count > 0) return byCode;

        // 「羽田空港」「関西国際空港」のような呼び方も受け付ける
        var name = q.EndsWith("国際空港", StringComparison.Ordinal) ? q[..^4] : q.EndsWith("空港", StringComparison.Ordinal) ? q[..^2] : q;
        if (name.Length == 0) return [];
        var hits = airports.Where(a => a.NameJa.Contains(name, StringComparison.OrdinalIgnoreCase)
            || (a.NameEn?.Contains(name, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        // 名前がちょうど一致する空港（例: 「出雲」）や、かっこの中が一致する空港（例: 「羽田」→ 東京(羽田)）があればそれだけにする
        var exact = hits.Where(a => a.NameJa == name || a.NameJa.EndsWith($"({name})", StringComparison.Ordinal)
            || string.Equals(a.NameEn, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return exact.Count > 0 ? exact : hits;
    }

    private static List<Airport> ResolveAirports(IReadOnlyList<Airport> airports, string query, string name)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new McpException($"{name} に{AirportHint}を指定してください。");
        var matches = MatchAirports(airports, query);
        return matches.Count switch
        {
            0 => throw new McpException($"{name} の「{query}」に当たる空港が見つかりません。search_airports で探してください。"),
            > 3 => throw new McpException($"{name} の「{query}」に当たる空港が多すぎます: "
                + string.Join("、", matches.Take(10).Select(a => $"{a.NameJa} ({a.Code})")) + "。IATA コードで指定してください。"),
            _ => matches,
        };
    }

    private async Task<Names> NamesAsync(CancellationToken ct)
    {
        var airports = client.AirportsAsync(ct);
        var terminals = client.TerminalTitlesAsync(ct);
        var statuses = client.FlightStatusTitlesAsync(ct);
        var operators = client.OperatorTitlesAsync(ct);
        return new Names((await airports).ToDictionary(a => "odpt.Airport:" + a.Code, a => a.NameJa), await terminals, await statuses, await operators);
    }

    /// <summary>ODPT の識別子（odpt.Airport:HND など）を日本語名に直す。マスタにないときは識別子の後ろ半分を返す。</summary>
    private sealed record Names(
        IReadOnlyDictionary<string, string> Airports,
        IReadOnlyDictionary<string, string> Terminals,
        IReadOnlyDictionary<string, string> Statuses,
        IReadOnlyDictionary<string, string> Operators)
    {
        public string? Airport(string? id) => id is null ? null : Airports.TryGetValue(id, out var n) ? $"{n} ({Json.Code(id)})" : Json.Code(id);
        public string? Terminal(string? id) => id is null ? null : Terminals.GetValueOrDefault(id, Json.Code(id)!);
        public string? Status(string? id) => id is null ? null : Statuses.GetValueOrDefault(id, Json.Code(id)!);
        public string? Operator(string? id) => id is null ? null : Operators.GetValueOrDefault(id, Json.Code(id)!);
    }
}
