"""Test bench for scripts/mvp_e2e.py: a fake Meta Graph API, the real bot process, and per-shop helpers.

Nothing here reaches WhatsApp. The bot runs with GraphApiBaseUrl pointed at the fake server, so every outbound message (text, buttons,
lists, PDFs) is captured, and voice notes / pictures are served from local files. The database is a throw-away Sqlite file.
"""
import base64
import hashlib
import hmac
import json
import os
import re
import sqlite3
import subprocess
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

SECRET, VERIFY, ADMIN = "e2e-secret", "e2e-verify", "e2e-admin"
REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
API = os.path.join(REPO, "src", "OrderTrackerBot.Api")


def meta_refusal(m):
    """The limits the real Cloud API enforces on an outbound message; it answers 400 and the seller sees nothing. None = accepted."""
    if m.get("type") == "text":
        n = len(m["text"].get("body") or "")
        return None if 0 < n <= 4096 else f"text body {n} chars"
    if m.get("type") != "interactive":
        return None
    i = m["interactive"]
    a, n = i.get("action", {}), len((i.get("body") or {}).get("text") or "")
    if not 0 < n <= 1024:
        return f"interactive body {n} chars"
    if i.get("type") == "button":
        r = [b["reply"] for b in a.get("buttons", [])]
        if not 1 <= len(r) <= 3:
            return f"{len(r)} buttons"
        if len({x["title"] for x in r}) < len(r) or len({x["id"] for x in r}) < len(r):
            return "duplicate button title or id"
        bad = [x["title"] for x in r if not 0 < len(x["title"]) <= 20 or len(x["id"]) > 256]
        return f"button title/id length {bad}" if bad else None
    if i.get("type") == "list":
        secs = a.get("sections", [])
        r = [x for s in secs for x in s["rows"]]
        if not 1 <= len(r) <= 10:
            return f"{len(r)} list rows"
        if len({x["id"] for x in r}) < len(r):
            return "duplicate list row id"
        bad = [x["title"] for x in r if not 0 < len(x["title"]) <= 24 or len(x["id"]) > 200 or len(x.get("description") or "") > 72]
        if bad or not 0 < len(a.get("button") or "") <= 20:
            return f"list title/id length {bad or a.get('button')}"
        if len(secs) > 1 and any(not s.get("title") for s in secs):
            return "section without a title"
    return None


class SpendCap(BaseException):
    """The run reached --max-usd. Not an Exception, so no case swallows it and goes on spending."""


class FakeMeta:
    def __init__(self, port, media_dir):
        self.port, self.media_dir = port, media_dir
        self.out, self.uploads, self.lock = {}, {}, threading.Lock()
        self.refused, self.bot = [], None
        outer = self

        class H(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, *a):
                pass

            def _send(self, code, body, ctype="application/json"):
                self.send_response(code)
                self.send_header("Content-Type", ctype)
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def do_GET(self):
                url = urllib.parse.urlparse(self.path)
                phone = urllib.parse.parse_qs(url.query).get("phone", [""])[0]
                if url.path == "/ui":
                    with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "mvp_chat_sim.html"), "rb") as f:
                        return self._send(200, f.read(), "text/html; charset=utf-8")
                if url.path == "/ui/out":
                    return self._send(200, json.dumps(outer.out.get(phone, [])).encode())
                if url.path == "/ui/state":
                    shop = Shop(outer.bot, phone, phone)
                    pending = outer.bot.sql("SELECT 1 FROM PendingWebhookMessages WHERE Sender=?", phone)
                    return self._send(200, json.dumps({"busy": bool(pending), "orders": shop.orders(), "products": shop.products(),
                                                       "expenses": shop.expenses(), "seller": shop.seller()}).encode())
                name = self.path.strip("/").split("/")[-1]
                path = os.path.join(outer.media_dir, name)
                if not os.path.isfile(path):
                    return self._send(404, b"{}")
                if self.path.startswith("/file/"):
                    with open(path, "rb") as f:
                        return self._send(200, f.read(), "application/octet-stream")
                mime = "audio/ogg" if name.endswith(".ogg") else "image/png" if name.endswith(".png") else "application/octet-stream"
                size = 9_000_000 if name.startswith("big") else os.path.getsize(path)
                self._send(200, json.dumps({"url": f"http://127.0.0.1:{outer.port}/file/{name}", "mime_type": mime, "file_size": size}).encode())

            def do_POST(self):
                te = self.headers.get("Transfer-Encoding", "")
                if "chunked" in te:
                    body = b""
                    while True:
                        n = int(self.rfile.readline().strip() or b"0", 16)
                        if n == 0:
                            self.rfile.readline()
                            break
                        body += self.rfile.read(n)
                        self.rfile.readline()
                else:
                    body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
                mid = f"wamid.{uuid.uuid4().hex}"
                if self.path.endswith("/media"):
                    with outer.lock:
                        outer.uploads[mid] = body
                    return self._send(200, json.dumps({"id": mid}).encode())
                msg = json.loads(body)
                if self.path.startswith("/ui/in"):
                    return self._send(outer.bot.webhook(msg), b"{}")
                why = meta_refusal(msg)
                if why:
                    with outer.lock:
                        outer.refused.append((msg.get("to"), why, flat(msg)[:160]))
                    return self._send(400, json.dumps({"error": {"message": why, "code": 131009}}).encode())
                msg["_id"], msg["_t"] = mid, time.time()
                with outer.lock:
                    outer.out.setdefault(msg.get("to", "?"), []).append(msg)
                self._send(200, json.dumps({"messages": [{"id": mid}]}).encode())

        self.srv = ThreadingHTTPServer(("127.0.0.1", port), H)
        threading.Thread(target=self.srv.serve_forever, daemon=True).start()


class Bot:
    def __init__(self, port, db, meta, log, extra=None):
        self.port, self.db, self.meta, self.log, self.extra = port, db, meta, log, extra or {}
        self.base = f"http://127.0.0.1:{port}"
        self.proc, self.max_usd = None, None
        meta.bot = self

    def start(self):
        env = dict(os.environ, ASPNETCORE_ENVIRONMENT="Development", ASPNETCORE_URLS=self.base,
                   ConnectionStrings__Default=f"Data Source={self.db}", WhatsApp__GraphApiBaseUrl=f"http://127.0.0.1:{self.meta.port}",
                   WhatsApp__PhoneNumberId="100", WhatsApp__AccessToken="fake", WhatsApp__AppSecret=SECRET, WhatsApp__VerifyToken=VERIFY,
                   Admin__ApiKey=ADMIN, OpenAi__ApiKey=os.environ.get("OPENAI_API_KEY") or "sk-proj-" + "0" * 48,
                   Features__SetupNudges="false", NO_PROXY="127.0.0.1,localhost", **self.extra)
        self.fh = open(self.log, "a")
        dll = os.path.join(API, "bin", "Debug", "net8.0", "OrderTrackerBot.Api.dll")
        self.proc = subprocess.Popen(["dotnet", dll], cwd=API, env=env, stdout=self.fh, stderr=subprocess.STDOUT)
        for _ in range(240):
            if self.http("GET", "/health")[0] == 200:
                return self
            if self.proc.poll() is not None:
                raise RuntimeError(f"bot exited, see {self.log}")
            time.sleep(0.25)
        raise RuntimeError("bot did not become healthy")

    def stop(self, hard=False):
        self.proc.kill() if hard else self.proc.terminate()
        self.proc.wait(30)

    def http(self, method, path, body=None, headers=None):
        data = body if isinstance(body, (bytes, type(None))) else json.dumps(body).encode()
        req = urllib.request.Request(self.base + path, data=data, method=method,
                                     headers={"Content-Type": "application/json", **(headers or {})})
        try:
            with urllib.request.build_opener(urllib.request.ProxyHandler({})).open(req, timeout=30) as r:
                return r.status, r.read()
        except urllib.error.HTTPError as e:
            return e.code, e.read()
        except (urllib.error.URLError, OSError):
            return 0, b""

    def webhook(self, message, signature=None):
        raw = json.dumps({"entry": [{"changes": [{"value": {"messages": [message]}}]}]}, ensure_ascii=False).encode()
        sig = signature if signature is not None else "sha256=" + hmac.new(SECRET.encode(), raw, hashlib.sha256).hexdigest()
        return self.http("POST", "/webhook/whatsapp", raw, {"X-Hub-Signature-256": sig} if sig else {})[0]

    def sql(self, q, *a):
        con = sqlite3.connect(f"file:{self.db}?mode=ro", uri=True, timeout=10)
        con.row_factory = sqlite3.Row
        try:
            return [dict(r) for r in con.execute(q, a)]
        finally:
            con.close()


def flat(msg):
    """What the seller sees of one outbound message: body, buttons, list rows, document name."""
    t = msg.get("type")
    if t == "text":
        return msg["text"]["body"]
    if t == "interactive":
        i = msg["interactive"]
        a = i.get("action", {})
        opts = [b["reply"]["title"] for b in a.get("buttons", [])] + [r["title"] for s in a.get("sections", []) for r in s["rows"]]
        return i["body"]["text"] + (" [" + " | ".join(opts) + "]" if opts else "")
    if t == "document":
        return f"<PDF/FILE {msg['document'].get('filename')}> {msg['document'].get('caption') or ''}"
    return f"<{t}>"


class Shop:
    """One seller on their own number. Steps: "text", ("tap", "label"), ("voice", file), ("img", file, caption), ("raw", dict), ("wait", s)."""

    def __init__(self, bot, phone, name):
        self.bot, self.phone, self.name = bot, phone, name
        self.results, self.text, self.new, self.slowest = [], "", [], 0.0
        self.last_secs = 0.0

    # --- sending ---
    def outbox(self):
        return self.bot.meta.out.get(self.phone, [])

    def _post(self, body, mid=None):
        cap = self.bot.max_usd
        if cap is not None:
            spent = self.bot.sql("SELECT COALESCE(SUM(CAST(EstimatedUsd AS REAL)), 0) AS Usd FROM AiCallLogs")[0]["Usd"]
            if spent >= cap:
                raise SpendCap(f"stopped: ${spent:.2f} of OpenAI used, the cap is ${cap:.2f} (--max-usd)")
        mid = mid or f"wamid.in.{uuid.uuid4().hex}"
        code = self.bot.webhook({"id": mid, "from": self.phone, "timestamp": str(int(time.time())), **body})
        return mid, code

    def _settle(self, mid, limit=70):
        t0 = time.time()
        while time.time() - t0 < limit:
            if not self.bot.sql("SELECT 1 FROM PendingWebhookMessages WHERE MessageId=?", mid):
                self.last_secs = time.time() - t0
                self.slowest = max(self.slowest, self.last_secs)
                return True
            time.sleep(0.08)
        return False

    def find_tap(self, label, old=False):
        """A button of the last reply; old=True looks through the whole chat for a stale one."""
        want = label if isinstance(label, (list, tuple)) else [label]
        for m in reversed(self.outbox() if old else self.new):
            a = m.get("interactive", {}).get("action", {})
            for w in want:
                for b in a.get("buttons", []):
                    if w.lower() in b["reply"]["title"].lower():
                        return m, "button_reply", b["reply"]
                for s in a.get("sections", []):
                    for r in s["rows"]:
                        if w.lower() in r["title"].lower():
                            return m, "list_reply", r
        return None

    def do(self, step, settle=True):
        if isinstance(step, str):
            body = {"type": "text", "text": {"body": step}}
        elif step[0] in ("tap", "tap_old"):
            hit = self.find_tap(step[1], step[0] == "tap_old")
            if not hit:
                self.trace.append(f"[no button like {step[1]!r}]")
                self.missing = True
                return None
            m, kind, r = hit
            body = {"type": "interactive", "context": {"id": m["_id"]}, "interactive": {"type": kind, kind: {"id": r["id"], "title": r["title"]}}}
        elif step[0] == "voice":
            body = {"type": "audio", "audio": {"id": step[1], "mime_type": "audio/ogg"}}
        elif step[0] == "img":
            body = {"type": "image", "image": {"id": step[1], "mime_type": "image/png", **({"caption": step[2]} if len(step) > 2 else {})}}
        elif step[0] == "raw":
            body = step[1]
        elif step[0] == "wait":
            time.sleep(step[1])
            return None
        n = len(self.outbox())
        mid, code = self._post(body)
        if code != 200:
            self.trace.append(f"[webhook http {code}]")
        if settle and not self._settle(mid):
            self.trace.append("[TIMEOUT 70s]")
            self.missing = True
        self.new = self.outbox()[n:]
        said = " || ".join(flat(m) for m in self.new)
        self.trace.append(f"{describe(step)} => {said}")
        self.text = said
        return mid

    def run(self, *steps):
        """Untested set-up steps."""
        self.trace, self.missing, self.all = [], False, ""
        for s in steps:
            self.do(s)
            self.all += " || " + self.text
        return self.all

    def case(self, cid, title, steps, expect, check):
        steps = steps if isinstance(steps, list) else [steps]
        try:
            self.run(*steps)
            res = check(self)
            bad = [k for k, v in res.items() if not v] if isinstance(res, dict) else ([] if res else ["expected result not met"])
            if self.missing:
                bad.append("a step could not run")
        except Exception as e:  # a broken check is reported as a failure, never hidden
            bad = [f"check error: {type(e).__name__}: {e}"]
        self.results.append({"id": cid, "shop": self.name, "title": title, "send": " ; ".join(describe(s) for s in steps), "expect": expect,
                             "status": "FAIL" if bad else "PASS", "why": "; ".join(bad), "trace": list(self.trace)})
        return not bad

    # --- reading ---
    def has(self, *words, where=None):
        t = (self.text if where is None else where).lower()
        return any(w.lower() in t for w in words)

    def sid(self):
        r = self.bot.sql("SELECT Id FROM Sellers WHERE WhatsAppPhoneNumber=?", self.phone)
        return r[0]["Id"] if r else -1

    def seller(self):
        r = self.bot.sql("SELECT * FROM Sellers WHERE WhatsAppPhoneNumber=?", self.phone)
        return r[0] if r else {}

    def products(self):
        return self.bot.sql("SELECT * FROM Products WHERE SellerId=? AND IsActive=1", self.sid())

    def product(self, name):
        exact = [p for p in self.products() if p["Name"].lower() == name.lower()]
        r = exact or [p for p in self.products() if name.lower() in p["Name"].lower()]
        return r[0] if r else None

    def stock(self, name):
        p = self.product(name)
        return p["StockQty"] if p else None

    def price(self, name):
        p = self.product(name)
        return float(p["Price"]) if p else None

    def cost(self, name):
        p = self.product(name)
        return float(p["CostPrice"]) if p and p["CostPrice"] is not None else None

    def orders(self, customer=None):
        rows = self.bot.sql("SELECT o.*, c.Name AS CName, c.Phone AS CPhone, c.Address AS CAddress FROM Orders o JOIN Customers c ON c.Id=o.CustomerId "
                            "WHERE o.SellerId=? ORDER BY o.Id", self.sid())
        for r in rows:
            r["Total"] = float(r["Total"])
            r["Items"] = {i["ProductNameSnapshot"]: i["Quantity"] for i in self.bot.sql("SELECT * FROM OrderItems WHERE OrderId=?", r["Id"])}
        return [r for r in rows if customer is None or customer.lower() in r["CName"].lower()]

    def order(self, customer):
        r = self.orders(customer)
        return r[-1] if r else None

    def customers(self):
        return self.bot.sql("SELECT * FROM Customers WHERE SellerId=?", self.sid())

    def expenses(self):
        return [float(e["Amount"]) for e in self.bot.sql("SELECT Amount FROM Expenses WHERE SellerId=?", self.sid())]


def describe(step):
    if isinstance(step, str):
        return step.replace("\n", " ⏎ ")
    if step[0] in ("tap", "tap_old"):
        return f"[{'tap' if step[0] == 'tap' else 'tap OLD'} {step[1] if isinstance(step[1], str) else step[1][0]}]"
    if step[0] == "raw":
        return f"[{step[1].get('type')}]"
    return "[" + " ".join(str(x) for x in step) + "]"


def digits(s):
    return re.sub(r"\D", "", s or "")
