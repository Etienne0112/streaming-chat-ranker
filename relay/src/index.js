// Streaming Chat Ranker login relay (Cloudflare Worker).
//
// CHZZK's login needs the application's client secret to turn a login code into a token and to
// renew that token every day. A secret cannot ship inside a desktop app, so it lives here and
// nowhere else. This worker stores nothing and logs nothing: it adds the secret to the three
// token calls and hands CHZZK's answer straight back to the app.

const CHZZK_API = "https://openapi.chzzk.naver.com";
const STATE_PATTERN = /^(\d{4,5})\.[0-9a-f]{32}$/;
const MAX_BODY_BYTES = 4096;

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const route = `${request.method} ${url.pathname.replace(/\/+$/, "") || "/"}`;

    try {
      switch (route) {
        case "GET /":
          return text("Streaming Chat Ranker relay");
        case "GET /chzzk/callback":
          return chzzkCallback(url);
        case "POST /chzzk/token":
          return await chzzkToken(request, env, (body) => ({
            grantType: "authorization_code",
            code: requireText(body.code, 256),
            state: requireState(body.state),
          }));
        case "POST /chzzk/refresh":
          return await chzzkToken(request, env, (body) => ({
            grantType: "refresh_token",
            refreshToken: requireText(body.refreshToken, 512),
          }));
        case "POST /chzzk/revoke":
          return await chzzkRevoke(request, env);
        default:
          return text("not found", 404);
      }
    } catch (error) {
      if (error instanceof BadRequest) {
        return json({ code: 400, message: error.message }, 400);
      }
      // Never echo upstream details: they could include what the app sent.
      return json({ code: 502, message: "relay error" }, 502);
    }
  },
};

class BadRequest extends Error {}

// CHZZK sends the browser here after login. The app is waiting on this computer, on the port
// it wrote into `state`, so the browser is sent on to it. Only 127.0.0.1 is ever a destination.
function chzzkCallback(url) {
  const code = url.searchParams.get("code") ?? "";
  const state = url.searchParams.get("state") ?? "";
  const match = STATE_PATTERN.exec(state);
  const port = match ? Number(match[1]) : 0;
  if (!code || code.length > 256 || port < 1024 || port > 65535) {
    return text("로그인 정보를 확인할 수 없습니다. Streaming Chat Ranker에서 다시 로그인해 주세요.", 400);
  }

  const target = new URL(`http://127.0.0.1:${port}/auth/chzzk/callback`);
  target.searchParams.set("code", code);
  target.searchParams.set("state", state);
  return new Response(null, {
    status: 302,
    headers: { Location: target.toString(), "Cache-Control": "no-store", "Referrer-Policy": "no-referrer" },
  });
}

async function chzzkToken(request, env, build) {
  const body = await readJson(request);
  const fields = build(body);
  const { clientId, clientSecret } = credentials(env);
  return forward(`${CHZZK_API}/auth/v1/token`, { ...fields, clientId, clientSecret });
}

async function chzzkRevoke(request, env) {
  const body = await readJson(request);
  const { clientId, clientSecret } = credentials(env);
  return forward(`${CHZZK_API}/auth/v1/token/revoke`, {
    clientId,
    clientSecret,
    token: requireText(body.token, 512),
    tokenTypeHint: "access_token",
  });
}

function credentials(env) {
  if (!env.CHZZK_CLIENT_ID || !env.CHZZK_CLIENT_SECRET) {
    throw new Error("relay is not configured");
  }
  return { clientId: env.CHZZK_CLIENT_ID, clientSecret: env.CHZZK_CLIENT_SECRET };
}

async function forward(endpoint, payload) {
  const upstream = await fetch(endpoint, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
  });
  // Pass CHZZK's own status and JSON through so the app can tell "log in again" from an outage.
  const answer = await upstream.text();
  return new Response(answer, {
    status: upstream.status,
    headers: { "Content-Type": "application/json; charset=utf-8", "Cache-Control": "no-store" },
  });
}

async function readJson(request) {
  // The desktop app sends no Origin header; a web page always does. Pages have no business here.
  if (request.headers.get("Origin")) {
    throw new BadRequest("browser requests are not accepted");
  }
  if (!(request.headers.get("Content-Type") ?? "").toLowerCase().startsWith("application/json")) {
    throw new BadRequest("send JSON");
  }
  const raw = await request.text();
  if (raw.length > MAX_BODY_BYTES) {
    throw new BadRequest("request too large");
  }
  try {
    const body = JSON.parse(raw);
    if (body === null || typeof body !== "object" || Array.isArray(body)) {
      throw new BadRequest("send a JSON object");
    }
    return body;
  } catch (error) {
    if (error instanceof BadRequest) {
      throw error;
    }
    throw new BadRequest("invalid JSON");
  }
}

function requireText(value, maxLength) {
  if (typeof value !== "string" || value.length === 0 || value.length > maxLength) {
    throw new BadRequest("missing or invalid field");
  }
  return value;
}

function requireState(value) {
  if (typeof value !== "string" || !STATE_PATTERN.test(value)) {
    throw new BadRequest("missing or invalid state");
  }
  return value;
}

function text(body, status = 200) {
  return new Response(body, {
    status,
    headers: { "Content-Type": "text/plain; charset=utf-8", "Cache-Control": "no-store" },
  });
}

function json(body, status = 200) {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "Content-Type": "application/json; charset=utf-8", "Cache-Control": "no-store" },
  });
}
