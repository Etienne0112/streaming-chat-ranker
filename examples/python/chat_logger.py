"""Prints counted chats from Streaming Chat Ranker.

    pip install websockets
    python chat_logger.py

Protocol reference: ../../docs/integration-guide.md
"""

import asyncio
import itertools
import json
import os
import sys
from pathlib import Path

import websockets

APP = {
    "name": "Python Chat Logger",
    "developer": "example",
    "description": "채팅을 콘솔에 출력하는 예제",
}
FIRST_PORT = int(os.environ.get("HUB_PORT", "17891"))
PORT_COUNT = 1 if "HUB_PORT" in os.environ else 10
TOKEN_FILE = Path(os.environ.get("LOCALAPPDATA", Path.home())) / "PythonChatLoggerExample" / "hub-token.txt"


class HubError(Exception):
    def __init__(self, error):
        super().__init__(error.get("message", ""))
        self.code = error.get("code", "")


class Hub:
    """One connection: sends requests, matches results by id, hands events to a callback."""

    def __init__(self, socket, on_event):
        self._socket = socket
        self._on_event = on_event
        self._ids = itertools.count(1)
        self._waiting = {}

    async def request(self, type_, **fields):
        request_id = str(next(self._ids))
        future = asyncio.get_running_loop().create_future()
        self._waiting[request_id] = future
        await self._socket.send(json.dumps({"id": request_id, "type": type_, **fields}))
        return await future

    async def listen(self):
        try:
            async for raw in self._socket:
                message = json.loads(raw)
                if message.get("type") == "result":
                    future = self._waiting.pop(message.get("id"), None)
                    if future is None or future.done():
                        continue
                    if message.get("ok"):
                        future.set_result(message.get("data"))
                    else:
                        future.set_exception(HubError(message.get("error", {})))
                elif message.get("type") == "event":
                    self._on_event(message.get("event"), message.get("data", {}))
        finally:
            for future in self._waiting.values():
                if not future.done():
                    future.set_exception(HubError({"code": "closed", "message": "연결이 끊어졌습니다."}))
            self._waiting.clear()


def on_event(name, data):
    if name == "chat" and data.get("counted"):
        print(f"[{data['platform']}] {data['nickname']}: {data['text']}", flush=True)


async def connect():
    for port in range(FIRST_PORT, FIRST_PORT + PORT_COUNT):
        try:
            return await websockets.connect(f"ws://127.0.0.1:{port}/hub", open_timeout=2)
        except (OSError, asyncio.TimeoutError, websockets.WebSocketException):
            continue
    return None


async def run():
    socket = await connect()
    if socket is None:
        print("Streaming Chat Ranker가 실행 중이 아닙니다. 3초 뒤 다시 시도합니다.", flush=True)
        return

    async with socket:
        hub = Hub(socket, on_event)
        listener = asyncio.create_task(hub.listen())
        try:
            signed_in = False
            token = TOKEN_FILE.read_text(encoding="utf-8").strip() if TOKEN_FILE.exists() else ""
            if token:
                try:
                    await hub.request("auth", token=token)
                    signed_in = True
                except HubError as error:
                    if error.code != "unauthorized":
                        raise

            if not signed_in:
                print("Streaming Chat Ranker 창에서 연동을 허용해 주세요.", flush=True)
                approved = await hub.request("auth.request", app=APP)
                TOKEN_FILE.parent.mkdir(parents=True, exist_ok=True)
                TOKEN_FILE.write_text(approved["token"], encoding="utf-8")

            await hub.request("subscribe", events=["chat"])
            ranking = await hub.request("ranking.get", period="today", top=3)
            print(
                f"연결되었습니다. 오늘 채팅 {ranking['totalMessages']}개, 참여 {ranking['participantCount']}명.",
                flush=True,
            )
            await listener
            print("연결이 끊어졌습니다. 다시 연결합니다.", flush=True)
        except HubError as error:
            print(f"연결하지 못했습니다: {error}", flush=True)
            if error.code == "denied":
                # Do not keep asking after the streamer said no.
                sys.exit(1)
        finally:
            listener.cancel()


async def main():
    while True:
        await run()
        await asyncio.sleep(3)


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        pass
