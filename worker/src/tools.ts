import type { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { z } from "zod";
import { type Airport, type Item, Json, nowJst, type OdptClient, UserError } from "./odpt.js";

// C# 版（src/JalFlightMcp/FlightTools.cs）と同じツールを同じ名前・同じ返し方で提供する。説明文やふるまいを変えるときは両方そろえる。

// 空港マスタの名前に含まれない、よく使う呼び方（小文字で引く）
const AIRPORT_ALIASES: Record<string, string[]> = {
  "東京": ["HND", "NRT"],
  tokyo: ["HND", "NRT"],
  "沖縄": ["OKA"],
  "関空": ["KIX"],
  "セントレア": ["NGO"],
};

const AIRPORT_HINT = "空港名（例: 羽田、新千歳、那覇）か IATA コード（例: HND）";
const DAY_NAMES = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
const DAY_NAMES_JA = ["日", "月", "火", "水", "木", "金", "土"];
const READ_ONLY = { readOnlyHint: true, idempotentHint: true, openWorldHint: true } as const;

export function registerTools(server: McpServer, client: OdptClient): void {
  const text = (result: unknown) => ({ content: [{ type: "text" as const, text: JSON.stringify(result) }] });

  server.registerTool("search_airports", {
    description: `空港名または IATA コードから空港を探す。ほかのツールの空港の指定に迷ったときに使う。
返した code（例: HND）は、ほかのツールの airport / from / to にそのまま使える。`,
    inputSchema: { query: z.string().describe("空港名の一部か IATA コード（例: 千歳、大阪、Honolulu、OKA）") },
    annotations: READ_ONLY,
  }, async ({ query }) => {
    if (!query.trim()) throw new UserError("query に空港名か IATA コードを指定してください。");
    const [airports, terminals] = await Promise.all([client.airports(), client.terminalTitles()]);
    const matches = matchAirports(airports, query);
    return text({
      airports: matches.slice(0, 20).map((a) => ({
        code: a.code,
        name: a.nameJa,
        name_en: a.nameEn,
        terminals: a.terminals.length > 0 ? a.terminals.map((t) => terminals.get(t) ?? Json.code(t)) : undefined,
      })),
      note: matches.length === 0 ? "見つかりませんでした。別の呼び方（都市名、英語名、IATA コード）で試してください。" : undefined,
    });
  });

  server.registerTool("get_flight_status", {
    description: `JAL グループの便名から、今日の運航状況（定刻・予定・実際の出発/到着時刻、遅延・欠航、ターミナル、搭乗口、案内文）を調べる。
「乗る便は遅れてる？」「何番ゲートから出る？」のようなときに使う。
今日の便だけが対象。国内線と国際線の両方を扱うが、分かるのは日本の空港での発着だけ（海外の空港での出発・到着は載らない）。
便名は JAL・J-AIR・日本エアコミューターなどが JL、日本トランスオーシャン航空・琉球エアーコミューターが NU、ジップエアが ZG。`,
    inputSchema: { flight_number: z.string().describe("便名（JL・NU・ZG と数字。数字だけなら JL を補い、数字は 3 桁にそろえる）") },
    annotations: READ_ONLY,
  }, async ({ flight_number }) => {
    const number = normalizeFlightNumber(flight_number);
    const filter: [string, string][] = [["odpt:flightNumber", number]];
    const [departures, arrivals, names] = await Promise.all([client.departures(filter), client.arrivals(filter), namesOf(client)]);

    // 出発情報と到着情報を、出発空港・到着空港の組で 1 区間にまとめる
    const legs = new Map<string, { from?: string; to?: string; dep?: Item; arr?: Item }>();
    for (const d of departures) {
      const [from, to] = [Json.str(d, "odpt:departureAirport"), Json.str(d, "odpt:destinationAirport")];
      const key = `${from}|${to}`;
      legs.set(key, { ...legs.get(key), from, to, dep: d });
    }
    for (const a of arrivals) {
      const [from, to] = [Json.str(a, "odpt:originAirport"), Json.str(a, "odpt:arrivalAirport")];
      const key = `${from}|${to}`;
      legs.set(key, { ...legs.get(key), from, to, arr: a });
    }

    return text({
      flight_number: number,
      legs: [...legs.values()].map(({ from, to, dep, arr }) => ({
        from: names.airport(from),
        to: names.airport(to),
        aircraft_type: Json.str(dep ?? arr, "odpt:aircraftType"),
        departure: dep && {
          scheduled: Json.str(dep, "odpt:scheduledDepartureTime"),
          estimated: Json.str(dep, "odpt:estimatedDepartureTime"),
          actual: Json.str(dep, "odpt:actualDepartureTime"),
          status: names.status(Json.str(dep, "odpt:flightStatus")),
          terminal: names.terminal(Json.str(dep, "odpt:departureAirportTerminal")),
          gate: Json.str(dep, "odpt:departureGate"),
          notice: notice(dep),
        },
        arrival: arr && {
          scheduled: Json.str(arr, "odpt:scheduledArrivalTime"),
          estimated: Json.str(arr, "odpt:estimatedArrivalTime"),
          actual: Json.str(arr, "odpt:actualArrivalTime"),
          status: names.status(Json.str(arr, "odpt:flightStatus")),
          terminal: names.terminal(Json.str(arr, "odpt:arrivalAirportTerminal")),
          gate: Json.str(arr, "odpt:arrivalGate"),
          notice: notice(arr),
        },
      })).sort((a, b) => ordinal(a.departure?.scheduled ?? a.arrival?.scheduled, b.departure?.scheduled ?? b.arrival?.scheduled)),
      updated_at: updatedAt(departures, arrivals),
      note: legs.size === 0
        ? `${number} は今日の JAL グループの運航情報にありません。便名を確かめるか、明日以降の国内線なら search_flight_schedule で時刻を調べてください。`
        : undefined,
    });
  });

  const boardInput = (departure: boolean) => ({
    airport: z.string().describe(`${departure ? "出発" : "到着"}する${AIRPORT_HINT}。「東京」なら羽田と成田の両方`),
    [departure ? "destination" : "origin"]: z.string().optional().describe(departure ? "行き先の空港で絞る（任意）" : "出発地の空港で絞る（任意）"),
    from_time: z.string().optional().describe("この時刻（HH:mm、定刻）以降の便。省略時は今から 30 分前以降"),
    to_time: z.string().optional().describe("この時刻（HH:mm、定刻）までの便（任意）"),
    irregular_only: z.boolean().default(false).describe("欠航・遅延など、平常どおりでない便だけにする"),
    limit: z.number().int().default(30).describe("返す件数 (1〜100)。既定 30"),
  });

  server.registerTool("list_departures", {
    description: `日本の空港の今日の JAL グループの出発便（国内線・国際線）を、空港の出発案内板のように定刻順で一覧する。予定・実際の出発時刻、状況（出発済み・遅延・欠航など）、ターミナル、搭乗口が分かる。
「羽田から札幌行きの次の便は？」「成田発の国際線で遅れているのは？」のようなときに使う。`,
    inputSchema: boardInput(true),
    annotations: READ_ONLY,
  }, async (args) => text(await listBoard(client, true, args.airport, args.destination as string | undefined, args)));

  server.registerTool("list_arrivals", {
    description: `日本の空港の今日の JAL グループの到着便（国内線・国際線）を、空港の到着案内板のように定刻順で一覧する。予定・実際の到着時刻、状況、ターミナルが分かる。
「那覇に着く便で遅れているのは？」「ホノルルからの便は何時に成田に着く？」のようなときに使う。`,
    inputSchema: boardInput(false),
    annotations: READ_ONLY,
  }, async (args) => text(await listBoard(client, false, args.airport, args.origin as string | undefined, args)));

  server.registerTool("search_flight_schedule", {
    description: `2 つの空港の間の JAL グループの国内線のフライト時刻表を、指定した日の分だけ出発時刻順に返す。便名、運航会社、出発・到着時刻、機材、備考（期間による時刻の違いなど）が分かる。
「来週金曜の羽田→福岡の最終便は？」「伊丹から那覇へ朝に出る便」のようなときに使う。今日の遅れや欠航は list_departures / get_flight_status で調べる。
日本トランスオーシャン航空・琉球エアーコミューターの運航便も含む。国際線の時刻表はデータがないので調べられない。`,
    inputSchema: {
      from: z.string().describe(`出発する${AIRPORT_HINT}。「東京」なら羽田と成田の両方`),
      to: z.string().describe(`到着する${AIRPORT_HINT}`),
      date: z.string().optional().describe("搭乗日（yyyy-MM-dd）。省略時は今日"),
      from_time: z.string().optional().describe("この時刻（HH:mm）以降に出発する便（任意）"),
      to_time: z.string().optional().describe("この時刻（HH:mm）までに出発する便（任意）"),
    },
    annotations: READ_ONLY,
  }, async ({ from, to, date, from_time, to_time }) => {
    const day = date === undefined ? nowJst().toISOString().slice(0, 10) : parseDay(date);
    const dayOfWeek = new Date(day + "T00:00:00Z").getUTCDay();
    const start = parseTime(from_time, "from_time");
    const end = parseTime(to_time, "to_time");

    const airports = await client.airports();
    const origins = resolveAirports(airports, from, "from");
    const destinations = resolveAirports(airports, to, "to");
    const pairs = origins.flatMap((o) => destinations.filter((t) => t.code !== o.code).map((t) => [o, t] as const));
    if (pairs.length === 0) throw new UserError("from と to に同じ空港が指定されています。");

    const [schedules, names] = await Promise.all([
      Promise.all(pairs.map(([o, t]) => client.schedule(o.code, t.code, DAY_NAMES[dayOfWeek]))),
      namesOf(client),
    ]);

    let lastValid: string | undefined;
    const flights = pairs.flatMap(([o, t], i) => schedules[i]
      .flatMap((s) => Json.items(s, "odpt:flightScheduleObject"))
      .filter((f) => {
        // 有効期間は「2026-10-25T00:00:00+09:00」の形なので、日付の部分を文字列のまま比べる
        const validFrom = Json.str(f, "odpt:isValidFrom")?.slice(0, 10);
        const validTo = Json.str(f, "odpt:isValidTo")?.slice(0, 10);
        if (validTo && (!lastValid || validTo > lastValid)) lastValid = validTo;
        return (!validFrom || validFrom <= day) && (!validTo || day <= validTo);
      })
      .map((f) => {
        const originOffset = Json.int(f, "odpt:originDayDifference") ?? 0;
        const destinationOffset = Json.int(f, "odpt:destinationDayDifference");
        const departure = Json.str(f, "odpt:originTime");
        return {
          originOffset,
          departure: departure ?? "",
          flight: {
            flight_numbers: Json.strs(f, "odpt:flightNumber"),
            operated_by: names.operator(Json.str(f, "odpt:airline")),
            from: `${o.nameJa} (${o.code})`,
            to: `${t.nameJa} (${t.code})`,
            departure,
            departure_day_offset: originOffset === 0 ? undefined : originOffset,
            arrival: Json.str(f, "odpt:destinationTime"),
            arrival_day_offset: destinationOffset !== undefined && destinationOffset !== originOffset ? destinationOffset - originOffset : undefined,
            aircraft_type: Json.str(f, "odpt:aircraftType"),
            remarks: Json.lang(f, "odpt:note", "ja"),
          },
        };
      }))
      .filter((x) => x.originOffset > 0 || inWindow(x.departure, start, end))
      .sort((a, b) => a.originOffset - b.originOffset || ordinal(a.departure, b.departure))
      .map((x) => x.flight);

    return text({
      date: `${day} (${DAY_NAMES_JA[dayOfWeek]})`,
      flights,
      note: flights.length > 0
        ? "remarks は JAL の時刻表の備考（例:「12/1-1/4・5分遅着」はその期間だけ到着が 5 分遅い）。時刻はすべて日本時間。"
        : lastValid && day > lastValid
          ? `時刻表のデータは ${lastValid} までです。それより先の日の便はまだ載っていません。`
          : "この区間・日付の JAL グループの国内線は見つかりませんでした（直行便がない区間か、国際線かもしれません）。",
    });
  });
}

// ---- 共通 ----

async function listBoard(
  client: OdptClient,
  departure: boolean,
  airport: string,
  other: string | undefined,
  { from_time, to_time, irregular_only, limit }: { from_time?: string; to_time?: string; irregular_only: boolean; limit: number },
) {
  if (limit < 1 || limit > 100) throw new UserError("limit は 1〜100 で指定してください。");
  const now = nowJst();
  let start = from_time === undefined ? new Date(now.getTime() - 30 * 60 * 1000).toISOString().slice(11, 16) : parseTime(from_time, "from_time");
  const end = parseTime(to_time, "to_time");
  // 0 時をまたいだ既定の開始時刻は、当日の始まりからにする
  if (from_time === undefined && now.getUTCHours() === 0) start = undefined;

  const airports = await client.airports();
  const here = resolveAirports(airports, airport, "airport");
  const others = other === undefined ? undefined
    : new Set(resolveAirports(airports, other, departure ? "destination" : "origin").map((a) => "odpt.Airport:" + a.code));

  const [hereProperty, otherProperty, prefix] = departure
    ? ["odpt:departureAirport", "odpt:destinationAirport", "Departure"]
    : ["odpt:arrivalAirport", "odpt:originAirport", "Arrival"];
  const [results, names] = await Promise.all([
    Promise.all(here.map((a) => {
      const filter: [string, string][] = [[hereProperty, "odpt.Airport:" + a.code]];
      return departure ? client.departures(filter) : client.arrivals(filter);
    })),
    namesOf(client),
  ]);

  const flights = results.flat()
    .filter((f) => !others || others.has(Json.str(f, otherProperty) ?? ""))
    .filter((f) => inWindow(Json.str(f, `odpt:scheduled${prefix}Time`), start, end))
    .filter((f) => !irregular_only || isIrregular(f, prefix))
    .sort((a, b) => ordinal(Json.str(a, `odpt:scheduled${prefix}Time`), Json.str(b, `odpt:scheduled${prefix}Time`)));

  return {
    airport: here.map((a) => `${a.nameJa} (${a.code})`).join("・"),
    flights: flights.slice(0, limit).map((f) => ({
      flight_number: Json.strs(f, "odpt:flightNumber").join("/"),
      from: here.length > 1 || !departure ? names.airport(Json.str(f, departure ? hereProperty : otherProperty)) : undefined,
      to: here.length > 1 || departure ? names.airport(Json.str(f, departure ? otherProperty : hereProperty)) : undefined,
      scheduled: Json.str(f, `odpt:scheduled${prefix}Time`),
      estimated: Json.str(f, `odpt:estimated${prefix}Time`),
      actual: Json.str(f, `odpt:actual${prefix}Time`),
      status: names.status(Json.str(f, "odpt:flightStatus")),
      terminal: names.terminal(Json.str(f, departure ? "odpt:departureAirportTerminal" : "odpt:arrivalAirportTerminal")),
      gate: Json.str(f, departure ? "odpt:departureGate" : "odpt:arrivalGate"),
      aircraft_type: Json.str(f, "odpt:aircraftType"),
      notice: notice(f),
    })),
    total: flights.length,
    updated_at: updatedAt(...results),
    note: flights.length > limit ? `${flights.length} 便のうち先頭 ${limit} 便です。from_time をずらすか limit を増やしてください。`
      : flights.length === 0 ? "条件に合う今日の JAL グループの便はありません。時刻の範囲を広げるか、明日以降なら search_flight_schedule を使ってください。"
      : undefined,
  };
}

const IRREGULAR_STATUSES = new Set(["Cancelled", "Delayed", "Diverted", "DestinationChanged", "Indefinite", "WeatherCheck", "BadWeather", "PostponedTomorrow", "LateArrival", "NewTime"]);

/** 欠航・遅延・案内文つきなど、平常どおりでない便。 */
function isIrregular(f: Item, prefix: string): boolean {
  if (IRREGULAR_STATUSES.has(Json.code(Json.str(f, "odpt:flightStatus")) ?? "")) return true;
  if (Json.lang(f, "odpt:flightInformationSummary", "ja") !== undefined) return true;
  const scheduled = Json.str(f, `odpt:scheduled${prefix}Time`);
  const latest = Json.str(f, `odpt:actual${prefix}Time`) ?? Json.str(f, `odpt:estimated${prefix}Time`);
  return scheduled !== undefined && latest !== undefined && latest > scheduled;
}

function notice(f: Item): string | undefined {
  const summary = Json.lang(f, "odpt:flightInformationSummary", "ja");
  const text = Json.lang(f, "odpt:flightInformationText", "ja");
  return summary && text ? `${summary}: ${text}` : summary ?? text;
}

function updatedAt(...results: Item[][]): string | undefined {
  return results.flat().map((f) => Json.str(f, "dc:date")).filter((d) => d !== undefined).sort().at(-1);
}

function ordinal(a: string | undefined, b: string | undefined): number {
  return (a ?? "") < (b ?? "") ? -1 : (a ?? "") > (b ?? "") ? 1 : 0;
}

function inWindow(time: string | undefined, start: string | undefined, end: string | undefined): boolean {
  return time === undefined || ((start === undefined || time >= start) && (end === undefined || time <= end));
}

function parseTime(value: string | undefined, name: string): string | undefined {
  if (value === undefined || !value.trim()) return undefined;
  const m = /^(\d{1,2}):(\d{2})$/.exec(value.trim());
  if (!m || Number(m[1]) > 23 || Number(m[2]) > 59) throw new UserError(`${name} は HH:mm の形で指定してください（例: 18:30）。`);
  return `${m[1].padStart(2, "0")}:${m[2]}`;
}

function parseDay(value: string): string {
  const s = value.trim();
  const d = new Date(s + "T00:00:00Z");
  if (!/^\d{4}-\d{2}-\d{2}$/.test(s) || Number.isNaN(d.getTime()) || d.toISOString().slice(0, 10) !== s)
    throw new UserError("date は yyyy-MM-dd の形で指定してください（例: 2026-11-03）。");
  return s;
}

/**
 * 便名を ODPT の書式（航空会社コード + 数字 3 桁以上）にそろえる。小文字や空白、数字の前の余分な 0 を受け付け、
 * 数字だけなら JL を補い、2 桁以下の数字は 0 で 3 桁に埋める。
 */
export function normalizeFlightNumber(value: string): string {
  let s = value.replace(/[ 　]/g, "").toUpperCase();
  // 便名は ICAO の 3 レター（JAL）で書かれることもあるので、IATA の JL に直す
  if (s.startsWith("JAL")) s = "JL" + s.slice(3);
  // 航空会社コードは英字を 1 文字以上含む 2 文字（JL、NU など）。数字だけの 4 桁の便名を、先頭 2 桁の航空会社コードと残り 2 桁の数字に分けて読まないようにする
  const m = /^([A-Z]{2}|[A-Z]\d|\d[A-Z])?(\d{1,4})$/.exec(s);
  if (!m) throw new UserError("flight_number は「JL・NU・ZG と数字」か数字だけの便名で指定してください。");
  return `${m[1] ?? "JL"}${String(Number(m[2])).padStart(3, "0")}`;
}

function matchAirports(airports: Airport[], query: string): Airport[] {
  const q = query.trim().replace(/（/g, "(").replace(/）/g, ")");
  const codes = AIRPORT_ALIASES[q.toLowerCase()];
  if (codes) return airports.filter((a) => codes.includes(a.code));
  const byCode = airports.filter((a) => a.code.toLowerCase() === q.toLowerCase());
  if (byCode.length > 0) return byCode;

  // 「羽田空港」「関西国際空港」のような呼び方も受け付ける
  const name = q.endsWith("国際空港") ? q.slice(0, -4) : q.endsWith("空港") ? q.slice(0, -2) : q;
  if (name.length === 0) return [];
  const lower = name.toLowerCase();
  const hits = airports.filter((a) => a.nameJa.toLowerCase().includes(lower) || (a.nameEn?.toLowerCase().includes(lower) ?? false));
  // 名前がちょうど一致する空港（例: 「出雲」）や、かっこの中が一致する空港（例: 「羽田」→ 東京(羽田)）があればそれだけにする
  const exact = hits.filter((a) => a.nameJa === name || a.nameJa.endsWith(`(${name})`) || a.nameEn?.toLowerCase() === lower);
  return exact.length > 0 ? exact : hits;
}

function resolveAirports(airports: Airport[], query: string, name: string): Airport[] {
  if (!query.trim()) throw new UserError(`${name} に${AIRPORT_HINT}を指定してください。`);
  const matches = matchAirports(airports, query);
  if (matches.length === 0) throw new UserError(`${name} の「${query}」に当たる空港が見つかりません。search_airports で探してください。`);
  if (matches.length > 3)
    throw new UserError(`${name} の「${query}」に当たる空港が多すぎます: ${matches.slice(0, 10).map((a) => `${a.nameJa} (${a.code})`).join("、")}。IATA コードで指定してください。`);
  return matches;
}

/** ODPT の識別子（odpt.Airport:HND など）を日本語名に直す。マスタにないときは識別子の後ろ半分を返す。 */
async function namesOf(client: OdptClient) {
  const [airports, terminals, statuses, operators] = await Promise.all([
    client.airports(), client.terminalTitles(), client.flightStatusTitles(), client.operatorTitles(),
  ]);
  const airportNames = new Map(airports.map((a) => ["odpt.Airport:" + a.code, a.nameJa]));
  const lookup = (map: Map<string, string>) => (id: string | undefined) => id === undefined ? undefined : map.get(id) ?? Json.code(id);
  return {
    airport: (id: string | undefined) => id === undefined ? undefined : airportNames.has(id) ? `${airportNames.get(id)} (${Json.code(id)})` : Json.code(id),
    terminal: lookup(terminals),
    status: lookup(statuses),
    operator: lookup(operators),
  };
}
