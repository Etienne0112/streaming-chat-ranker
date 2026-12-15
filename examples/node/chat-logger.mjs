// Prints counted chats from Streaming Chat Ranker. Needs Node.js 22 or newer, no packages.
//   node chat-logger.mjs
// Protocol reference: ../../docs/integration-guide.md

import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { homedir } from "node:os";
import { join } from "node:path";

const APP = {
  name: "Node Chat Logger",
  developer: "example",
  description: "채팅을 콘솔에 출력하는 예제",
};
const FIRST_PORT = Number(process.env.HUB_PORT ?? 17891);
const PORT_COUNT = process.env.HUB_PORT ? 1 : 10;
const tokenDirectory = join(process.env.LOCALAPPDATA ?? homedir(), "NodeChatLoggerExample");
const tokenFile = join(tokenDirectory, "hub-token.txt");

function readToken() {
  try {
    return readFileSync(tokenFile, "utf8").trim();
  } catch {
    return "";
  }
}

function saveToken(token) {
  mkdirSync(tokenDirectory, { recursive: true });
  writeFileSync(tokenFile, token);
}

function open(port) {
  return new Promise((resolve, reject) => {
    const socket = new WebSocket(`ws://127.0.0.1:${port}/hub`);
    socket.addEventListener("open", () => resolve(socket), { once: true });
    socket.addEventListener("error", () => reject(new Error("not running")), { once: true });
  });
}

async function connect() {
  for (let port = FIRST_PORT; port < FIRST_PORT + PORT_COUNT; port++) {
    try {
      return await open(port);
    } catch {
      // Try the next port.
    }
  }
  return null;
}

async function run() {
  const socket = await connect();
  if (!socket) {
    console.log("Streaming Chat Ranker가 실행 중이 아닙니다. 3초 뒤 다시 시도합니다.");
    return;
  }

  let nextId = 0;
  const waiting = new Map();

  // Sends one request and resolves with its "data", or rejects with its error.
  function request(type, fields = {}) {
    const id = String(++nextId);
    return new Promise((resolve, reject) => {
      waiting.set(id, { resolve, reject });
      socket.send(JSON.stringify({ id, type, ...fields }));
    });
  }

  socket.addEventListener("message", (event) => {
    const message = JSON.parse(event.data);
    if (message.type === "result") {
      const pending = waiting.get(message.id);
      waiting.delete(message.id);
      if (pending) {
        message.ok ? pending.resolve(message.data) : pending.reject(message.error);
      }
    } else if (message.type === "event" && message.event === "chat" && message.data.counted) {
      const chat = message.data;
      console.log(`[${chat.platform}] ${chat.nickname}: ${chat.text}`);
    }
  });

  const closed = new Promise((resolve) => socket.addEventListener("close", resolve, { once: true }));
  closed.then(() => {
    for (const pending of waiting.values()) {
      pending.reject({ code: "closed", message: "연결이 끊어졌습니다." });
    }
    waiting.clear();
  });

  try {
    let signedIn = false;
    const saved = readToken();
    if (saved) {
      try {
        await request("auth", { token: saved });
        signedIn = true;
      } catch (error) {
        if (error.code !== "unauthorized") throw error;
      }
    }

    if (!signedIn) {
      console.log("Streaming Chat Ranker 창에서 연동을 허용해 주세요.");
      const approved = await request("auth.request", { app: APP });
      saveToken(approved.token);
    }

    await request("subscribe", { events: ["chat"] });
    const ranking = await request("ranking.get", { period: "today", top: 3 });
    console.log(`연결되었습니다. 오늘 채팅 ${ranking.totalMessages}개, 참여 ${ranking.participantCount}명.`);
    await closed;
    console.log("연결이 끊어졌습니다. 다시 연결합니다.");
  } catch (error) {
    console.log(`연결하지 못했습니다: ${error.message ?? error}`);
    socket.close();
    if (error.code === "denied") {
      // Do not keep asking after the streamer said no.
      process.exit(1);
    }
  }
}

while (true) {
  await run();
  await new Promise((resolve) => setTimeout(resolve, 3000));
}
