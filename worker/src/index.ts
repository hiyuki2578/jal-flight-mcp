import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { WebStandardStreamableHTTPServerTransport } from "@modelcontextprotocol/sdk/server/webStandardStreamableHttp.js";
import { BASE_URL, OdptClient } from "./odpt.js";
import { registerTools } from "./tools.js";

export interface Env {
  /** ODPT 開発者サイトで発行したアクセストークン（シークレット）。 */
  ODPT_ACCESS_TOKEN?: string;
  /** /mcp を呼ぶときに Authorization: Bearer で渡すトークン（シークレット）。ODPT のトークンを他人に使われないようにする。 */
  MCP_AUTH_TOKEN?: string;
  /** 接続先の ODPT API。テストでモックサーバーに向けるときだけ変える。 */
  ODPT_BASE_URL?: string;
}

const VERSION = "1.0.0";

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);
    if (url.pathname !== "/mcp")
      return new Response("jal-flight-mcp: MCP のエンドポイントは /mcp です。\n", { status: url.pathname === "/" ? 200 : 404 });

    if (!env.MCP_AUTH_TOKEN)
      return new Response("MCP_AUTH_TOKEN が設定されていません。wrangler secret put MCP_AUTH_TOKEN で設定してください。\n", { status: 500 });
    if (!(await authorized(request, env.MCP_AUTH_TOKEN)))
      return new Response("Unauthorized\n", { status: 401, headers: { "WWW-Authenticate": "Bearer" } });

    // セッションを持たない（stateless）使い方。リクエストごとにサーバーを作り、応答は SSE ではなく JSON で返す
    const server = new McpServer({ name: "jal-flight-mcp", version: VERSION });
    registerTools(server, new OdptClient(env.ODPT_ACCESS_TOKEN, env.ODPT_BASE_URL || BASE_URL));
    const transport = new WebStandardStreamableHTTPServerTransport({ sessionIdGenerator: undefined, enableJsonResponse: true });
    await server.connect(transport);
    return transport.handleRequest(request);
  },
} satisfies ExportedHandler<Env>;

/** Authorization: Bearer のトークンを、長さや内容で応答時間が変わらないようにハッシュしてから比べる。 */
async function authorized(request: Request, expected: string): Promise<boolean> {
  const given = /^Bearer\s+(.+)$/i.exec(request.headers.get("Authorization") ?? "")?.[1]?.trim() ?? "";
  const digest = (s: string) => crypto.subtle.digest("SHA-256", new TextEncoder().encode(s));
  const [a, b] = await Promise.all([digest(given), digest(expected)]);
  return crypto.subtle.timingSafeEqual(a, b) && given.length > 0;
}
