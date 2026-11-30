import http from "node:http";
import fs from "node:fs";
const settings = JSON.parse(fs.readFileSync("/fixture/settings.json", "utf8"));
let events = [],
  pending = [],
  released = false;
const json = (r, status, body) => {
  r.writeHead(status, { "content-type": "application/json" });
  r.end(JSON.stringify(body));
};
function complete(res, body) {
  const base = {
      id: "chatcmpl-local-fixture",
      created: Math.floor(Date.now() / 1000),
      model: "fixture-openclaw-no-ai",
    },
    text = "OPENCLAW_LOCAL_BACKEND_OK";
  if (body.stream) {
    res.writeHead(200, { "content-type": "text/event-stream" });
    for (const delta of [{ role: "assistant", content: "" }, { content: text }])
      res.write(
        "data: " +
          JSON.stringify({
            ...base,
            object: "chat.completion.chunk",
            choices: [{ index: 0, delta, finish_reason: null }],
          }) +
          "\n\n",
      );
    res.write(
      "data: " +
        JSON.stringify({
          ...base,
          object: "chat.completion.chunk",
          choices: [{ index: 0, delta: {}, finish_reason: "stop" }],
          usage: { prompt_tokens: 1, completion_tokens: 1, total_tokens: 2 },
        }) +
        "\n\n",
    );
    res.end("data: [DONE]\n\n");
  } else
    json(res, 200, {
      ...base,
      object: "chat.completion",
      choices: [
        {
          index: 0,
          message: { role: "assistant", content: text },
          finish_reason: "stop",
        },
      ],
      usage: { prompt_tokens: 1, completion_tokens: 1, total_tokens: 2 },
    });
}
http
  .createServer(async (req, res) => {
    if (req.url === "/healthz") return json(res, 200, { ok: true });
    if (req.url.startsWith("/fixture/")) {
      if (req.headers["x-fixture-control"] !== settings.controlKey)
        return json(res, 403, {});
      if (req.url === "/fixture/status")
        return json(res, 200, {
          events,
          pending: pending.length,
          completionCount: events.filter((x) => x.kind === "completion").length,
        });
      if (req.url === "/fixture/release" && req.method === "POST") {
        released = true;
        for (const p of pending.splice(0)) complete(p.res, p.body);
        return json(res, 200, { released: true });
      }
      return json(res, 404, {});
    }
    if (req.headers.authorization !== "Bearer " + settings.backendKey)
      return json(res, 401, {});
    if (req.url === "/v1/models" && req.method === "GET") {
      events.push({ kind: "catalog" });
      return json(res, 200, {
        object: "list",
        data: [
          {
            id: "fixture-openclaw-no-ai",
            object: "model",
            created: 1,
            owned_by: "local",
          },
        ],
      });
    }
    if (req.url !== "/v1/chat/completions" || req.method !== "POST")
      return json(res, 404, {});
    let chunks = [],
      size = 0;
    for await (const c of req) {
      size += c.length;
      if (size > 2000000) return json(res, 413, {});
      chunks.push(c);
    }
    let body;
    try {
      body = JSON.parse(Buffer.concat(chunks).toString());
    } catch {
      return json(res, 400, {});
    }
    const tools = body.tools?.length ?? 0;
    events.push({ kind: "completion", toolCount: tools });
    if (tools || body.model !== "fixture-openclaw-no-ai")
      return json(res, 400, {});
    if (events.filter((x) => x.kind === "completion").length !== 1)
      return json(res, 409, {});
    if (released) complete(res, body);
    else pending.push({ res, body });
  })
  .listen(9000, "0.0.0.0");
