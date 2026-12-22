#!/usr/bin/python3

import asyncio
import json
import os
import re
import shutil
import socket
import sys
import time

ROOT = os.path.realpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
WORKSPACE = os.path.join(ROOT, ".build", "read-page")
PACKAGE = "@playwright/mcp@0.0.87"
HIDDEN_TOOLS = {"browser_run_code_unsafe", "browser_file_upload"}
SESSION = re.compile(r"\d{1,12}")
FILENAME = re.compile(r"\w[\w-]*\.(txt|png|jpe?g)")
MAX_SESSIONS = 6
IDLE_SECONDS = 600
CONNECT_TIMEOUT = 8

SESSION_PROPERTY = {
    "type": "string",
    "description": "Your story id. Calls with the same session share one browser; other agents' sessions are other browsers.",
}
INSTRUCTIONS = (
    "Every tool takes `session`: pass your story id, the same in every call. Each session has a browser of its own, "
    "so other agents never move your page. Call browser_close when you are done, so the browser is free for others. "
    "The browser reaches only the public internet. Files named in `filename` are saved under .build/read-page/."
)


def is_public(text):
    try:
        b = socket.inet_pton(socket.AF_INET6, text)
    except OSError:
        b = socket.inet_pton(socket.AF_INET, text)
        if b[0] in (0, 10, 127) or b[0] >= 224:
            return False
        return {
            100: (b[1] & 0xC0) != 64,
            169: b[1] != 254,
            172: (b[1] & 0xF0) != 16,
            192: b[1] != 168 and not (b[1] == 0 and b[2] in (0, 2)),
            198: (b[1] & 0xFE) != 18 and not (b[1] == 51 and b[2] == 100),
            203: not (b[1] == 0 and b[2] == 113),
        }.get(b[0], True)
    if b[:12] == bytes(10) + b"\xff\xff" or (b[:4] == b"\x00\x64\xff\x9b" and not any(b[4:12])):
        return is_public(socket.inet_ntop(socket.AF_INET, b[12:]))
    return ((b[0] & 0xE0) == 0x20
            and b[:2] != b"\x20\x02"
            and b[:4] != b"\x20\x01\x00\x00"
            and b[:4] != b"\x20\x01\x0d\xb8")


async def pump(reader, writer):
    try:
        while True:
            data = await reader.read(65536)
            if not data:
                break
            writer.write(data)
            await writer.drain()
        writer.write_eof()
    except OSError:
        pass


async def serve_socks(browser_reader, browser_writer):
    site_writer = None

    def reply(code):
        browser_writer.write(bytes([5, code, 0, 1, 0, 0, 0, 0, 0, 0]))

    try:
        version, methods = await browser_reader.readexactly(2)
        if version != 5:
            return
        await browser_reader.readexactly(methods)
        browser_writer.write(b"\x05\x00")
        _, command, _, kind = await browser_reader.readexactly(4)
        if kind == 1:
            host = socket.inet_ntop(socket.AF_INET, await browser_reader.readexactly(4))
        elif kind == 4:
            host = socket.inet_ntop(socket.AF_INET6, await browser_reader.readexactly(16))
        elif kind == 3:
            length = (await browser_reader.readexactly(1))[0]
            host = (await browser_reader.readexactly(length)).decode("ascii")
        else:
            reply(8)
            return
        port = int.from_bytes(await browser_reader.readexactly(2), "big")
        if command != 1:
            reply(7)
            return

        try:
            infos = await asyncio.get_running_loop().getaddrinfo(host, port, type=socket.SOCK_STREAM)
        except OSError:
            reply(4)
            return
        addresses = [info[4][0] for info in infos if is_public(info[4][0].split("%")[0])]
        if not addresses:
            reply(2)
            return
        for address in addresses:
            try:
                site_reader, site_writer = await asyncio.wait_for(
                    asyncio.open_connection(address, port), CONNECT_TIMEOUT)
                break
            except (OSError, asyncio.TimeoutError):
                continue
        else:
            reply(4)
            return

        reply(0)
        await asyncio.gather(pump(browser_reader, site_writer), pump(site_reader, browser_writer))
    except (OSError, asyncio.IncompleteReadError, UnicodeDecodeError):
        pass
    finally:
        for writer in (browser_writer, site_writer):
            if writer is not None:
                writer.close()


class Browser:

    def __init__(self, proxy_port):
        self.proxy_port = proxy_port
        self.process = None
        self.pending = {}
        self.next_id = 0
        self.last_used = time.monotonic()

    async def start(self):
        npx = shutil.which("npx")
        if npx is None:
            raise RuntimeError("npx not found")
        self.process = await asyncio.create_subprocess_exec(
            npx, "--prefix", ROOT, "--yes", "--prefer-offline", PACKAGE,
            "--isolated",
            "--browser", "chrome",
            "--proxy-server", f"socks5://127.0.0.1:{self.proxy_port}",
            "--proxy-bypass", "<-loopback>",
            "--ignore-roots",
            "--output-dir", os.path.join(WORKSPACE, "browser"),
            "--no-webmcp",
            "--timeout-navigation", "30000",
            cwd=WORKSPACE, stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.DEVNULL, limit=64 * 1024 * 1024)
        asyncio.ensure_future(self._read())
        await self.request("initialize", {
            "protocolVersion": "2025-06-18", "capabilities": {},
            "clientInfo": {"name": "agent-browser", "version": "1"}})
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def _send(self, message):
        self.process.stdin.write((json.dumps(message) + "\n").encode())

    async def request(self, method, params):
        self.next_id += 1
        future = asyncio.get_running_loop().create_future()
        self.pending[self.next_id] = future
        self._send({"jsonrpc": "2.0", "id": self.next_id, "method": method, "params": params})
        await self.process.stdin.drain()
        return await future

    async def _read(self):
        while True:
            line = await self.process.stdout.readline()
            if not line:
                break
            message = json.loads(line)
            if "method" in message:
                if "id" in message:
                    reply = {"result": {}} if message["method"] == "ping" else \
                        {"error": {"code": -32601, "message": "not supported"}}
                    self._send({"jsonrpc": "2.0", "id": message["id"], **reply})
                continue
            future = self.pending.pop(message.get("id"), None)
            if future is not None and not future.done():
                future.set_result(message)
        for future in self.pending.values():
            if not future.done():
                future.set_exception(RuntimeError("the browser process ended"))
        self.pending.clear()

    @property
    def alive(self):
        return self.process is not None and self.process.returncode is None

    async def close(self):
        if not self.alive:
            return
        self.process.stdin.close()
        try:
            await asyncio.wait_for(self.process.wait(), 10)
        except asyncio.TimeoutError:
            self.process.kill()


class Server:
    def __init__(self, proxy_port):
        self.proxy_port = proxy_port
        self.sessions = {}
        self.spare = None
        self.tools = None
        self.write_lock = asyncio.Lock()
        self.session_lock = asyncio.Lock()

    async def write(self, message):
        async with self.write_lock:
            sys.stdout.write(json.dumps(message) + "\n")
            sys.stdout.flush()

    async def new_browser(self):
        browser = Browser(self.proxy_port)
        await browser.start()
        return browser

    async def list_tools(self):
        if self.tools is None:
            self.spare = self.spare or await self.new_browser()
            listed = await self.spare.request("tools/list", {})
            self.tools = []
            for tool in listed["result"]["tools"]:
                if tool["name"] in HIDDEN_TOOLS:
                    continue
                schema = tool.setdefault("inputSchema", {"type": "object"})
                schema.setdefault("properties", {})["session"] = SESSION_PROPERTY
                schema["required"] = ["session"] + [r for r in schema.get("required", []) if r != "session"]
                self.tools.append(tool)
        return {"tools": self.tools}

    async def browser_for(self, session):
        async with self.session_lock:
            browser = self.sessions.get(session)
            if browser is not None and browser.alive:
                return browser
            self.sessions.pop(session, None)
            if len(self.sessions) >= MAX_SESSIONS:
                return None
            if self.spare is not None and self.spare.alive:
                browser, self.spare = self.spare, None
            else:
                browser = await self.new_browser()
            self.sessions[session] = browser
            return browser

    async def call_tool(self, params):
        name = params.get("name")
        arguments = dict(params.get("arguments") or {})
        session = str(arguments.pop("session", ""))
        if name in HIDDEN_TOOLS:
            return error_result(f"{name} is not available here.")
        if not SESSION.fullmatch(session):
            return error_result("Pass your story id as `session` (digits only), the same in every call.")
        filename = arguments.get("filename")
        if filename is not None and not FILENAME.fullmatch(str(filename)):
            return error_result("`filename` is a bare .txt, .png or .jpg name such as {id}.txt; the file goes under .build/read-page/.")
        browser = await self.browser_for(session)
        if browser is None:
            return error_result(f"All {MAX_SESSIONS} browsers are in use by other agents. Wait a minute and call "
                                "again, or read the page with read-page.")
        browser.last_used = time.monotonic()
        try:
            response = await browser.request("tools/call", {"name": name, "arguments": arguments})
        except RuntimeError as e:
            self.sessions.pop(session, None)
            return error_result(f"The browser for this session stopped ({e}). Call again to start a new one.")
        browser.last_used = time.monotonic()
        if name == "browser_close":
            self.sessions.pop(session, None)
            await browser.close()
        if "error" in response:
            return error_result(response["error"].get("message", "error"))
        return response["result"]

    async def reap_idle(self):
        while True:
            await asyncio.sleep(30)
            now = time.monotonic()
            for session, browser in list(self.sessions.items()):
                if now - browser.last_used > IDLE_SECONDS or not browser.alive:
                    self.sessions.pop(session, None)
                    await browser.close()

    async def handle(self, message):
        method, request_id = message.get("method"), message.get("id")
        if request_id is None:
            return
        try:
            if method == "initialize":
                result = {
                    "protocolVersion": message.get("params", {}).get("protocolVersion", "2025-06-18"),
                    "capabilities": {"tools": {}},
                    "serverInfo": {"name": "agent-browser", "version": "1"},
                    "instructions": INSTRUCTIONS,
                }
            elif method == "ping":
                result = {}
            elif method == "tools/list":
                result = await self.list_tools()
            elif method == "tools/call":
                result = await self.call_tool(message.get("params") or {})
            else:
                await self.write({"jsonrpc": "2.0", "id": request_id,
                                  "error": {"code": -32601, "message": f"{method} is not supported"}})
                return
        except Exception as e:
            result = error_result(f"agent-browser failed: {type(e).__name__}: {e}")
        await self.write({"jsonrpc": "2.0", "id": request_id, "result": result})

    async def close_all(self):
        for browser in [self.spare, *self.sessions.values()]:
            if browser is not None:
                await browser.close()


def error_result(text):
    return {"content": [{"type": "text", "text": text}], "isError": True}


async def main():
    os.makedirs(os.path.join(WORKSPACE, "browser"), exist_ok=True)
    os.environ["PATH"] = os.pathsep.join([os.environ.get("PATH", ""), "/opt/homebrew/bin", "/usr/local/bin"])

    proxy = await asyncio.start_server(serve_socks, "127.0.0.1", 0)
    server = Server(proxy.sockets[0].getsockname()[1])
    reaper = asyncio.ensure_future(server.reap_idle())

    loop = asyncio.get_running_loop()
    stdin = asyncio.StreamReader(limit=64 * 1024 * 1024)
    await loop.connect_read_pipe(lambda: asyncio.StreamReaderProtocol(stdin), sys.stdin)
    tasks = set()
    while True:
        line = await stdin.readline()
        if not line:
            break
        if not line.strip():
            continue
        task = asyncio.ensure_future(server.handle(json.loads(line)))
        tasks.add(task)
        task.add_done_callback(tasks.discard)

    reaper.cancel()
    await server.close_all()
    proxy.close()


if __name__ == "__main__":
    asyncio.run(main())
