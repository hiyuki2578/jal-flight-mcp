/** 利用者に見せるエラー。ツールの結果に isError で返す（C# 版の McpException に当たる）。 */
export class UserError extends Error {}

/** 空港マスタの 1 件。code は IATA の 3 レターコード（例: HND）。 */
export interface Airport {
  code: string;
  nameJa: string;
  nameEn?: string;
  terminals: string[];
}

export type Item = Record<string, unknown>;
type Filters = [string, string][];

export const BASE_URL = "https://api.odpt.org/api/v4/";
export const JAL_OPERATOR = "odpt.Operator:JAL";

// マスタ（空港・ターミナル・運行状況・事業者）はめったに変わらないので 1 日、時刻表は 1 時間覚えておく。
// リアルタイムの出発・到着情報は数分ごとに変わるので覚えない。
// Worker のインスタンス（isolate）ごとのメモリに置くので、インスタンスが入れ替われば取り直す。
const MASTER_TTL = 24 * 60 * 60 * 1000;
const SCHEDULE_TTL = 60 * 60 * 1000;
const cache = new Map<string, { expires: number; value: Promise<Item[]> }>();

/** 日本時間の今。年月日・時分は getUTC* で読む（日本は夏時間がないので 9 時間ずらすだけでよい）。 */
export function nowJst(): Date {
  return new Date(Date.now() + 9 * 60 * 60 * 1000);
}

/**
 * 公共交通オープンデータセンター（ODPT）の API v4 を呼ぶクライアント。アクセストークンは Worker のシークレット ODPT_ACCESS_TOKEN から読む。
 * 日本航空のデータは odpt:operator=odpt.Operator:JAL で絞って取得する。
 */
export class OdptClient {
  constructor(
    private readonly token: string | undefined,
    private readonly baseUrl: string = BASE_URL,
  ) {}

  // ---- リアルタイム情報 ----

  /** 当日のリアルタイム出発情報。filters は odpt:departureAirport などの絞り込み。 */
  departures(filters: Filters): Promise<Item[]> {
    return this.get("odpt:FlightInformationDeparture", [["odpt:operator", JAL_OPERATOR], ...filters]);
  }

  /** 当日のリアルタイム到着情報。filters は odpt:arrivalAirport などの絞り込み。 */
  arrivals(filters: Filters): Promise<Item[]> {
    return this.get("odpt:FlightInformationArrival", [["odpt:operator", JAL_OPERATOR], ...filters]);
  }

  // ---- 時刻表 ----

  /** 出発空港・到着空港・曜日のフライト時刻表。1 回の応答は最大 1000 件で打ち切られるので、必ず空港と曜日で絞る。 */
  schedule(originCode: string, destinationCode: string, day: string): Promise<Item[]> {
    return this.cached(`schedule:${originCode}:${destinationCode}:${day}`, SCHEDULE_TTL, () =>
      this.get("odpt:FlightSchedule", [
        ["odpt:operator", JAL_OPERATOR],
        ["odpt:originAirport", "odpt.Airport:" + originCode],
        ["odpt:destinationAirport", "odpt.Airport:" + destinationCode],
        ["odpt:calendar", "odpt.Calendar:" + day],
      ]));
  }

  // ---- マスタ ----

  async airports(): Promise<Airport[]> {
    const json = await this.cached("airport", MASTER_TTL, () => this.get("odpt:Airport", []));
    return json
      .map((a) => ({
        code: Json.code(Json.str(a, "owl:sameAs")) ?? "",
        nameJa: Json.lang(a, "odpt:airportTitle", "ja") ?? Json.str(a, "dc:title") ?? "",
        nameEn: Json.lang(a, "odpt:airportTitle", "en"),
        terminals: Json.strs(a, "odpt:airportTerminal"),
      }))
      .filter((a) => a.code.length > 0);
  }

  /** odpt.AirportTerminal:HND.Terminal1 → 第1ターミナル のような日本語名。 */
  terminalTitles(): Promise<Map<string, string>> {
    return this.titles("odpt:AirportTerminal", "odpt:airportTerminalTitle");
  }

  /** odpt.FlightStatus:Departed → 出発済み のような日本語名。 */
  flightStatusTitles(): Promise<Map<string, string>> {
    return this.titles("odpt:FlightStatus", "odpt:flightStatusTitle");
  }

  /** odpt.Operator:JTA → 日本トランスオーシャン航空 のような日本語名（時刻表の運航会社に使う）。 */
  operatorTitles(): Promise<Map<string, string>> {
    return this.titles("odpt:Operator", "odpt:operatorTitle");
  }

  private async titles(type: string, titleProperty: string): Promise<Map<string, string>> {
    const json = await this.cached(type, MASTER_TTL, () => this.get(type, []));
    const titles = new Map<string, string>();
    for (const item of json) {
      const id = Json.str(item, "owl:sameAs");
      const title = Json.lang(item, titleProperty, "ja") ?? Json.str(item, "dc:title");
      if (id && title) titles.set(id, title);
    }
    return titles;
  }

  /** 結果を ttl のあいだ覚えておく。失敗した取得は覚えずに次の呼び出しで取り直す。 */
  private cached(key: string, ttl: number, factory: () => Promise<Item[]>): Promise<Item[]> {
    const now = Date.now();
    const entry = cache.get(key);
    if (entry && entry.expires > now) return entry.value;
    const value = factory();
    cache.set(key, { expires: now + ttl, value });
    value.catch(() => {
      if (cache.get(key)?.value === value) cache.delete(key);
    });
    return value;
  }

  // ---- 共通 ----

  private async get(type: string, filters: Filters): Promise<Item[]> {
    const token = this.token?.trim();
    if (!token)
      throw new UserError("ODPT のアクセストークンが設定されていません。https://developer.odpt.org/ でユーザー登録して発行したトークンを、Worker のシークレット ODPT_ACCESS_TOKEN に入れてください。");

    const query = [...filters, ["acl:consumerKey", token]]
      // 名前のコロンも %3A にして送る（acl%3AconsumerKey）。コロン付きのパラメーター名を扱えない実行環境があるため。ODPT はどちらでも受け付ける
      .map(([k, v]) => `${encodeURIComponent(k)}=${encodeURIComponent(v)}`)
      .join("&");
    const response = await fetch(`${this.baseUrl.replace(/\/?$/, "/")}${type}?${query}`, {
      headers: { Accept: "application/json" },
    });
    const body = await response.text();

    // エラーのときは本文が JSON ではなく「Invalid acl:consumerKey.」のような文になる
    if (!response.ok) {
      const detail = body.slice(0, 200).trim();
      throw new UserError(
        response.status === 401 || response.status === 403
          ? `ODPT API がアクセストークンを受け付けませんでした（HTTP ${response.status}: ${detail}）。シークレット ODPT_ACCESS_TOKEN を確認してください。`
          : response.status === 429
            ? "ODPT API の呼び出し回数の上限に達しました。しばらく待ってから試してください。"
            : `ODPT API がエラーを返しました（HTTP ${response.status}: ${detail}）。`,
      );
    }
    let json: unknown;
    try {
      json = JSON.parse(body);
    } catch {
      throw new UserError("ODPT API の応答を読めませんでした。");
    }
    if (!Array.isArray(json)) throw new UserError("ODPT API の応答を読めませんでした。");
    return json as Item[];
  }
}

/** ODPT の JSON-LD を読む補助関数。項目はないことが多いので、ないときは undefined や空を返す。 */
export const Json = {
  str(e: unknown, name: string): string | undefined {
    const v = (e as Item | undefined)?.[name];
    return typeof v === "string" ? v : undefined;
  },

  int(e: unknown, name: string): number | undefined {
    const v = (e as Item | undefined)?.[name];
    return typeof v === "number" ? v : undefined;
  },

  /** 文字列 1 つでも配列でも、文字列の並びとして読む。 */
  strs(e: unknown, name: string): string[] {
    const v = (e as Item | undefined)?.[name];
    if (typeof v === "string") return [v];
    return Array.isArray(v) ? v.filter((x): x is string => typeof x === "string") : [];
  },

  /** {"ja": "...", "en": "..."} の多言語の値から 1 つの言語を取り出す。 */
  lang(e: unknown, name: string, lang: string): string | undefined {
    const v = (e as Item | undefined)?.[name];
    return v && typeof v === "object" && !Array.isArray(v) ? Json.str(v, lang) : undefined;
  },

  items(e: unknown, name: string): Item[] {
    const v = (e as Item | undefined)?.[name];
    return Array.isArray(v) ? (v as Item[]) : [];
  },

  /** odpt.Airport:HND → HND のように、コロンより後ろの識別子を取り出す。 */
  code(id: string | undefined): string | undefined {
    return id === undefined ? undefined : id.slice(id.indexOf(":") + 1);
  },
};
