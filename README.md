# jal-flight-mcp

[公共交通オープンデータセンター（ODPT）](https://www.odpt.org/) が配信する[日本航空のデータ](https://ckan.odpt.org/dataset/?license_id=odpt-ptodbl&_organization_limit=0&organization=jal)で、JAL グループの発着状況とフライト時刻表を調べる MCP サーバー。ローカル用の stdio 版（C#、`src/`）と、Cloudflare Workers で動くリモート版（TypeScript、`worker/`）がある。ツールはどちらも同じ。

> [!IMPORTANT]
> **非公式**のツールです。日本航空株式会社・公共交通オープンデータ協議会とは関係がありません。
> 利用には [ODPT 開発者サイト](https://developer.odpt.org/)でのユーザー登録とアクセストークンが必要で、データは[公共交通オープンデータ基本ライセンス](https://developer.odpt.org/terms)に従います。

## ツール

| ツール | 使う API | 内容 |
|---|---|---|
| `get_flight_status` | `odpt:FlightInformationDeparture`、`odpt:FlightInformationArrival` | 便名から今日の運航状況（定刻・予定・実際の発着時刻、状況、ターミナル、搭乗口、遅延・欠航の案内文）。国際線は日本の空港側だけ |
| `list_departures` | `odpt:FlightInformationDeparture` | 日本の空港の今日の出発便（国内線・国際線）を定刻順に。行き先・時刻・「平常どおりでない便だけ」で絞れる |
| `list_arrivals` | `odpt:FlightInformationArrival` | 日本の空港の今日の到着便（国内線・国際線）を定刻順に。出発地・時刻・「平常どおりでない便だけ」で絞れる |
| `search_flight_schedule` | `odpt:FlightSchedule` | 2 空港間の、指定した日の国内線のフライト時刻表。運航会社（日本トランスオーシャン航空・琉球エアーコミューター）、機材、備考 |
| `search_airports` | `odpt:Airport`、`odpt:AirportTerminal` | 空港名・IATA コードから空港を探す |

空港は「羽田」「新千歳」「那覇空港」「HND」のように指定できる。「東京」は羽田と成田、「大阪」は伊丹と関西の両方を調べる。

JAL の時刻表データは国内線だけなので、国際線は当日の発着状況しか調べられない。

便名は JAL・J-AIR・日本エアコミューター・北海道エアシステムなどが `JL`、日本トランスオーシャン航空・琉球エアーコミューターが `NU`、ジップエア（リアルタイム情報だけ）が `ZG`。数字だけなら `JL` を補い、ICAO の `JAL` で始まる便名も `JL` に直して扱う。

## 使い方

[mise](https://mise.jdx.dev/) で .NET SDK を入れてビルドする。

```sh
mise install
mise run publish   # ./dist/jal-flight-mcp（.NET ランタイム不要の単一バイナリ）
```

### Claude Code

```sh
claude mcp add jal-flight --scope user -e ODPT_ACCESS_TOKEN=アクセストークン -- "$PWD/dist/jal-flight-mcp"
```

### Codex

```toml
[mcp_servers.jal-flight]
command = "/absolute/path/to/jal-flight-mcp"
env = { ODPT_ACCESS_TOKEN = "アクセストークン" }
```

## Cloudflare Workers 版

`worker/` を Cloudflare Workers にデプロイすると、Streamable HTTP の MCP サーバー（`https://<Worker の URL>/mcp`）として使える。セッションを持たない（stateless）作りで、応答は JSON で返す。

ODPT のトークンを他人に使われないよう、`/mcp` は `Authorization: Bearer <MCP_AUTH_TOKEN>` がないと 401 を返す。

```sh
mise install
cd worker
npm install
npx wrangler login
npx wrangler secret put ODPT_ACCESS_TOKEN   # ODPT のアクセストークン
npx wrangler secret put MCP_AUTH_TOKEN      # 自分で決めた長いランダムな文字列（例: openssl rand -hex 32）
cd .. && mise run worker-deploy
```

Claude Code からは次のように登録する。

```sh
claude mcp add jal-flight --scope user --transport http https://<Worker の URL>/mcp --header "Authorization: Bearer <MCP_AUTH_TOKEN>"
```

ローカルで試すときは `worker/.dev.vars` に `ODPT_ACCESS_TOKEN=…` と `MCP_AUTH_TOKEN=…` を書いて `mise run worker-dev`（`http://127.0.0.1:8787/mcp`）。

claude.ai のカスタムコネクタは OAuth での認証を前提にしていて Bearer トークンを渡せないので、この作りでは Claude Code や Codex など、ヘッダーを付けられるクライアントから使う。

## しくみ

- ODPT API v4（`https://api.odpt.org/api/v4/odpt:<型>`）を `odpt:operator=odpt.Operator:JAL` で絞って呼ぶ。
- 1 回の応答は最大 1000 件で打ち切られる（時刻表は全体で 1000 件を超える。リアルタイム情報は 1 日 900 件ほど）ので、時刻表は出発空港・到着空港・曜日（`odpt:calendar`）で絞って取る。
- 時刻表は曜日ごとのデータに有効期間（`odpt:isValidFrom`〜`odpt:isValidTo`）付きの便が並んでいるので、指定日の曜日を引いてから有効期間で絞る。
- リアルタイム情報は当日分だけで、時刻は `HH:mm` の文字列。便名は「航空会社コード + 数字 3 桁以上」（2 桁以下は 0 で埋める）なので、渡された便名をこの形にそろえる（数字だけなら JL を補う）。国際線の時刻はその空港の現地時刻（日本の空港なので日本時間）。
- 時刻表の便には「12/1-1/4・5分遅着」のような備考（`odpt:note`）が付くので、`remarks` としてそのまま返す。
- 空港・ターミナル・運行状況・事業者の名前はマスタ（`odpt:Airport` など）から引いて 1 日、時刻表は 1 時間プロセス内で覚えておく（Workers 版は isolate ごとのメモリなので、入れ替わると取り直す）。リアルタイム情報は覚えない。
- 接続先は環境変数（Workers 版は変数）`ODPT_BASE_URL` で変えられる（テストでモックサーバーに向けるため）。
- C# 版と Workers 版は、ツールの名前・引数・説明文・返す JSON をそろえてある。片方を直したらもう片方も直す。

スモークテスト（MCP の initialize と tools/list。ODPT API には問い合わせない）:

```sh
python3 .github/scripts/smoke_test.py dist/jal-flight-mcp
```
