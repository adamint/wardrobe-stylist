#!/usr/bin/env python3
"""End-to-end smoke test for a running Cloakroom (stdlib only).

Usage: python3 tests/smoke.py <web-url> <admin-invite-code> <admin-email> [--allow-remote]

It creates accounts, so it only runs against localhost unless --allow-remote is passed. Passwords are random and
never printed. To run it again with the same admin, set CLOAKROOM_SMOKE_PASSWORD before the first run and keep it.

Covers sign-up, ownership isolation between two accounts, upload idempotency, background processing,
stale-approval rejection, outfits, similar pieces, ideas, related looks, previews, trips, sizing, the stylist,
and MCP tool calls with a personal token.
"""
import json, os, secrets, struct, sys, time, uuid, zlib, urllib.parse, urllib.request, urllib.error, http.cookiejar

args = [a for a in sys.argv[1:] if a != "--allow-remote"]
if len(args) != 3:
    sys.exit(__doc__)
BASE, CODE, EMAIL = args[0].rstrip("/"), args[1], args[2]
HOST = urllib.parse.urlsplit(BASE).hostname or ""
if not (HOST in ("localhost", "127.0.0.1", "::1") or HOST.endswith(".localhost")) and "--allow-remote" not in sys.argv:
    sys.exit(f"Refusing to create test accounts on {BASE}. Pass --allow-remote if you really mean it.")
ADMIN_PASSWORD = os.environ.get("CLOAKROOM_SMOKE_PASSWORD") or secrets.token_urlsafe(24)


def png(width, height, pixel):
    rows = b"".join(b"\x00" + b"".join(bytes(pixel(x, y)) for x in range(width)) for y in range(height))
    chunk = lambda t, d: struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xFFFFFFFF)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b"")


def shirt(stripes=True, color=(40, 60, 120)):
    def pixel(x, y):
        inside = 60 < x < 260 and 50 < y < 350 or (20 < x < 300 and 50 < y < 160)
        if not inside:
            return (236, 232, 224)
        if stripes and (x // 8) % 2 == 0:
            return (245, 245, 245)
        return color
    return png(320, 400, pixel)


class Client:
    def __init__(self, token=None):
        self.jar = http.cookiejar.CookieJar()
        self.opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(self.jar))
        self.token = token

    def call(self, method, path, body=None, form=None, expect=None):
        headers = {"X-Cloakroom": "1"}
        data = None
        if self.token:
            headers["Authorization"] = f"Bearer {self.token}"
        if form is not None:
            boundary = uuid.uuid4().hex
            parts = []
            for name, value in form:
                if isinstance(value, tuple):
                    filename, content = value
                    parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"; filename="{filename}"\r\nContent-Type: application/octet-stream\r\n\r\n'.encode() + content + b"\r\n")
                else:
                    parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"\r\n\r\n{value}\r\n'.encode())
            data = b"".join(parts) + f"--{boundary}--\r\n".encode()
            headers["Content-Type"] = f"multipart/form-data; boundary={boundary}"
        elif body is not None:
            data = json.dumps(body).encode()
            headers["Content-Type"] = "application/json"
        req = urllib.request.Request(BASE + path, data=data, method=method, headers=headers)
        # Sign-in endpoints allow 10 requests a minute, and a full run makes more than that. Wait out a 429 unless the
        # check is about the limit itself.
        for attempt in range(4):
            try:
                with self.opener.open(req, timeout=60) as r:
                    status, raw, retry_after = r.status, r.read(), None
            except urllib.error.HTTPError as e:
                status, raw, retry_after = e.code, e.read(), e.headers.get("Retry-After")
            if status != 429 or expect == 429 or attempt == 3:
                break
            time.sleep(min(int(retry_after) if (retry_after or "").isdigit() else 20, 65))
        if expect is not None and status != expect:
            raise AssertionError(f"{method} {path} -> {status}, expected {expect}: {raw[:400]!r}")
        try:
            return status, json.loads(raw) if raw else None
        except ValueError:
            return status, raw


def check(condition, message):
    if not condition:
        raise AssertionError(message)
    print("  ok:", message)


adam = Client()
status, _ = adam.call("POST", "/api/auth/signup", {"code": CODE, "email": EMAIL, "password": ADMIN_PASSWORD, "displayName": "Adam"})
if status != 200:
    adam.call("POST", "/api/auth/signin", {"email": EMAIL, "password": ADMIN_PASSWORD}, expect=200)
_, me = adam.call("GET", "/api/me", expect=200)
check(me["signedIn"] and me["isAdmin"], "admin signed in")

_, invite = adam.call("POST", "/api/admin/invites", {"email": f"parent-{uuid.uuid4().hex[:6]}@example.com", "displayName": "Mum"}, expect=200)
mum = Client()
mum_password = secrets.token_urlsafe(24)
mum.call("POST", "/api/auth/signup", {"code": invite["code"], "email": invite["email"], "password": mum_password}, expect=200)
check(True, "second account accepted its invite")
anon = Client()
anon.call("POST", "/api/auth/signup", {"code": invite["code"], "email": invite["email"], "password": secrets.token_urlsafe(24)}, expect=400)
check(True, "invite can't be reused")

csrf = Client()
csrf.jar = adam.jar
csrf.opener = adam.opener
req = urllib.request.Request(BASE + "/api/trips", data=b"{}", method="POST", headers={"Content-Type": "application/json"})
try:
    adam.opener.open(req)
    raise AssertionError("cookie write without header was accepted")
except urllib.error.HTTPError as e:
    check(e.code == 403, "cookie writes without the request header are rejected")

request_id = str(uuid.uuid4())
form = [("requestId", request_id), ("category", "shirt"), ("photos", ("shirt.png", shirt()))]
_, first = adam.call("POST", "/api/garments", form=form, expect=200)
_, again = adam.call("POST", "/api/garments", form=form, expect=200)
check(first["id"] == again["id"] and again["existing"], "repeated upload returns the same garment")
gid = first["id"]

for _ in range(60):
    _, g = adam.call("GET", f"/api/garments/{gid}", expect=200)
    if any(r["status"] == "ready" for r in g["revisions"]):
        break
    time.sleep(1)
check(any(r["status"] == "ready" for r in g["revisions"]), "worker produced a catalogue draft")
check(g["color"] is not None and g["pattern"] is not None, f"proposed labels: {g['color']}, {g['pattern']}")
check(g["category"] == "shirt", "confirmed category kept")

mum.call("GET", f"/api/garments/{gid}", expect=404)
mum.call("GET", g["original"].replace(BASE, ""), expect=404)
check(True, "another account can't read the garment or its photo")
adam.call("GET", g["original"].replace(BASE, ""), expect=200)

rev1 = next(r for r in g["revisions"] if r["status"] == "ready")
_, r2 = adam.call("POST", f"/api/garments/{gid}/revisions", {"instruction": "looser crop and a bit brighter", "requestId": str(uuid.uuid4())}, expect=200)
for _ in range(60):
    _, g = adam.call("GET", f"/api/garments/{gid}", expect=200)
    if next(r for r in g["revisions"] if r["id"] == r2["id"])["status"] == "ready":
        break
    time.sleep(1)
check(next(r for r in g["revisions"] if r["id"] == rev1["id"])["status"] == "superseded", "older draft superseded")
adam.call("POST", f"/api/garments/{gid}/revisions/{rev1['id']}/approve", expect=409)
check(True, "stale revision can't be approved")
adam.call("POST", f"/api/garments/{gid}/revisions/{r2['id']}/approve", expect=200)
_, again = adam.call("POST", f"/api/garments/{gid}/revisions/{r2['id']}/approve", expect=200)
check(again.get("unchanged"), "repeated approval is a no-op")
adam.call("POST", f"/api/garments/{gid}/save", expect=200)

ids = [gid]
for category, colour, stripes in [("trousers", (120, 120, 120), False), ("sneakers", (250, 250, 250), False), ("coat", (180, 140, 90), False)]:
    _, created = adam.call("POST", "/api/garments", form=[("requestId", str(uuid.uuid4())), ("category", category), ("photos", (f"{category}.png", shirt(stripes, colour)))], expect=200)
    ids.append(created["id"])
time.sleep(4)
for i in ids[1:]:
    adam.call("POST", f"/api/garments/{i}/save", expect=200)

_, looks = adam.call("POST", "/api/outfits/generate", {"occasion": "casual", "locked": [gid]}, expect=200)
check(looks["looks"] and any(p["garmentId"] == gid for p in looks["looks"][0]["pieces"]), "generated look keeps the pinned piece")
_, outfit = adam.call("POST", "/api/outfits", {"name": "Test look", "occasion": "casual", "items": [{"garmentId": i} for i in ids[:3]]}, expect=200)
oid = outfit["outfit"]["id"]
mum.call("POST", "/api/outfits", {"items": [{"garmentId": gid}]}, expect=400)
check(True, "outfits can't use another account's garments")
adam.call("POST", f"/api/outfits/{oid}/wore", {"rating": 4}, expect=200)
stale = outfit["outfit"]["version"]
adam.call("PATCH", f"/api/outfits/{oid}", {"name": "Renamed", "expectedVersion": stale}, expect=200)
adam.call("PATCH", f"/api/outfits/{oid}", {"name": "Conflict", "expectedVersion": stale}, expect=409)
check(True, "conflicting outfit edit is rejected")

_, today = adam.call("GET", "/api/today", expect=200)
check("weather" in today and today["weather"]["assumption"], "today explains its weather source")
check(today.get("season") in ("winter", "spring", "summer", "autumn"), "today names the season")

_, similar = adam.call("GET", f"/api/garments/{gid}/similar?count=3", expect=200)
check(all(s["garment"]["id"] != gid for s in similar["similar"]) and all(s["why"] for s in similar["similar"]), "similar pieces exclude the piece itself and explain why")
mum.call("GET", f"/api/garments/{gid}/similar", expect=404)
check(True, "similar pieces can't be read across accounts")
_, ideas = adam.call("GET", "/api/outfits/ideas", expect=200)
labels = {i["occasion"] for i in ideas["ideas"]}
check({"casual", "errands", "work-from-home", "date", "dinner-party", "winter-day"} <= labels, "ideas cover the everyday categories")
check(any(i.get("look") and i["look"]["pieces"] for i in ideas["ideas"]), "at least one idea has a look")
_, related = adam.call("GET", f"/api/outfits/{oid}/related", expect=200)
check("saved" in related and "swaps" in related, "related outfits respond for a saved look")
mum.call("GET", f"/api/outfits/{oid}/related", expect=404)
check(True, "related outfits can't be read across accounts")

_, portrait = adam.call("POST", "/api/portraits", form=[("photo", ("me.png", shirt(False, (200, 160, 130))))], expect=200)
mum.call("POST", "/api/visualizations", {"portraitId": portrait["id"], "garmentIds": [gid], "mode": "board", "requestId": str(uuid.uuid4())}, expect=404)
check(True, "a portrait can't be used by another account")
rid = str(uuid.uuid4())
_, preview = adam.call("POST", "/api/visualizations", {"portraitId": portrait["id"], "garmentIds": ids[:3], "mode": "board", "requestId": rid}, expect=200)
_, again = adam.call("POST", "/api/visualizations", {"portraitId": portrait["id"], "garmentIds": ids[:3], "mode": "board", "requestId": rid}, expect=200)
check(again["id"] == preview["id"], "previews are idempotent per request id")
for _ in range(30):
    _, preview = adam.call("GET", f"/api/visualizations/{preview['id']}", expect=200)
    if preview["status"] in ("ready", "failed"):
        break
    time.sleep(1)
check(preview["status"] == "ready" and preview.get("result"), "look board preview is made")
_, listing = adam.call("GET", "/api/visualizations", expect=200)
if not listing["tryOnAvailable"]:
    adam.call("POST", "/api/visualizations", {"portraitId": portrait["id"], "garmentIds": [gid], "mode": "tryon", "requestId": str(uuid.uuid4())}, expect=409)
    check(True, "try-on is refused when no image provider is set up")
adam.call("DELETE", f"/api/portraits/{portrait['id']}", expect=204)
adam.call("GET", f"/api/visualizations/{preview['id']}", expect=404)
check(True, "deleting a portrait deletes its previews")
_, trip = adam.call("POST", "/api/trips", {"destination": "Chicago", "startDate": time.strftime("%Y-%m-%d"), "endDate": time.strftime("%Y-%m-%d", time.gmtime(time.time() + 86400)), "activities": ["business meetings"], "dressCode": "business", "walking": "lots", "luggage": "carry-on"}, expect=200)
adam.call("POST", f"/api/trips/{trip['id']}/entries", {"label": "Umbrella"}, expect=200)
_, trip = adam.call("POST", f"/api/trips/{trip['id']}/generate", expect=200)
check(any(e["label"] == "Umbrella" and e["manual"] for e in trip["entries"]), "manual items survive regeneration")

# A piece made for hiking, so the planner has something to build the hiking look from.
_, hiking = adam.call("POST", "/api/garments", form=[("requestId", str(uuid.uuid4())), ("category", "hiking trousers"), ("photos", ("hiking.png", shirt(False, (90, 110, 80))))], expect=200)
time.sleep(4)
adam.call("POST", f"/api/garments/{hiking['id']}/save", expect=200)

leave = time.strftime("%Y-%m-%d", time.gmtime(time.time() + 3 * 86400))
_, multi = adam.call("POST", "/api/trips", {"startDate": leave, "stops": [
    {"place": "Chicago", "days": 2, "activities": ["business meetings"]},
    {"place": "Denver", "days": 3, "activities": ["hiking"]}], "dressCode": "business", "walking": "lots", "luggage": "carry-on"}, expect=200)
check(multi["endDate"] == time.strftime("%Y-%m-%d", time.gmtime(time.time() + 7 * 86400)), "trip length comes from the days in each place")
_, multi = adam.call("POST", f"/api/trips/{multi['id']}/generate", expect=200)
check(len({d["place"] for d in multi["days"]}) == 2 and len(multi["days"]) == 5, "each day has its place and weather")
# A wardrobe with other pieces tagged for hiking (like the demo seed) may fill the slot with one of those instead.
_, owned = adam.call("GET", "/api/garments", expect=200)
made_for_hiking = {hiking["id"]} | {g["id"] for g in owned if "hiking" in [o.lower() for o in g.get("occasions") or []]}
check(any(e["kind"] == "outfit" and e["event"] == "Hiking" and e.get("garmentId") in made_for_hiking for e in multi["entries"]), "hiking gets its own look, with a hiking piece")
hiking_boots = {g["id"] for g in owned if "hiking" in (g.get("category") or "").lower() and "boot" in (g.get("category") or "").lower()}
check(any(e["kind"] == "missing" and "Hiking boots" in e["label"] for e in multi["entries"])
      or any(e["kind"] == "outfit" and e["event"] == "Hiking" and e.get("garmentId") in hiking_boots for e in multi["entries"]),
      "specialty kit is listed when you don't own it, or worn when you do")
check(all(e["reason"] for e in multi["entries"] if e["kind"] == "outfit"), "every planned piece has a reason")
adam.call("DELETE", f"/api/garments/{hiking['id']}?confirm=true", expect=204)

_, trousers = adam.call("GET", f"/api/garments/{ids[1]}", expect=200)
adam.call("PATCH", f"/api/garments/{ids[1]}", {"brand": "Smoke Tailors", "size": "32/32", "fit": "good", "expectedVersion": trousers["version"]}, expect=200)
_, advice = adam.call("GET", "/api/sizes/advice?brand=Smoke%20Tailors&category=trousers", expect=200)
check(advice["suggestion"] == "32/32" and advice["confidence"] in ("medium", "high"), "a piece that fits well becomes size advice")
_, other = mum.call("GET", "/api/sizes/advice?brand=Smoke%20Tailors&category=trousers", expect=200)
check(other.get("suggestion") is None, "size advice only uses the caller's own pieces")
_, entry = adam.call("POST", "/api/sizes", {"category": "running shoes", "brand": "Smoke Run", "size": "10.5"}, expect=200)
_, advice = adam.call("GET", "/api/sizes/advice?brand=Smoke%20Run&category=running%20shoes", expect=200)
check(advice["suggestion"] == "10.5", "a size entered by hand is used")
mum.call("DELETE", f"/api/sizes/{entry['id']}", expect=404)
adam.call("DELETE", f"/api/sizes/{entry['id']}", expect=204)
check(True, "only the owner can delete a size")

_, convo = adam.call("POST", "/api/stylist", {"message": "What should I wear to dinner?"}, expect=200)
check(convo["messages"][-1]["role"] == "assistant", "stylist replied")

_, token = adam.call("POST", "/api/tokens", {"name": "smoke"}, expect=200)
mcp = Client(token["token"])
init = {"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": "list_garments", "arguments": {}}}
req = urllib.request.Request(BASE + "/mcp", data=json.dumps(init).encode(), method="POST",
                             headers={"Authorization": f"Bearer {token['token']}", "Content-Type": "application/json", "Accept": "application/json, text/event-stream"})
with urllib.request.urlopen(req, timeout=30) as r:
    text = r.read().decode()
check(gid in text, "MCP list_garments returns the caller's garments")
similar_call = {"jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {"name": "similar_garments", "arguments": {"garment_id": gid}}}
req = urllib.request.Request(BASE + "/mcp", data=json.dumps(similar_call).encode(), method="POST",
                             headers={"Authorization": f"Bearer {token['token']}", "Content-Type": "application/json", "Accept": "application/json, text/event-stream"})
with urllib.request.urlopen(req, timeout=30) as r:
    text = r.read().decode()
check('similar' in text and '"isError":true' not in text, "MCP similar_garments works")
req = urllib.request.Request(BASE + "/mcp", data=json.dumps(init).encode(), method="POST", headers={"Content-Type": "application/json", "Accept": "application/json, text/event-stream"})
try:
    urllib.request.urlopen(req, timeout=30)
    raise AssertionError("anonymous MCP call accepted")
except urllib.error.HTTPError as e:
    check(e.code == 401 and "resource_metadata" in e.headers.get("WWW-Authenticate", ""), "anonymous MCP call gets an OAuth challenge")

# Orders and product links. The shop names and links are made up, so the worker's lookups find nothing and it asks.
run = uuid.uuid4().hex[:8]
order = {"retailer": f"Cloakroom Smoke {run}", "orderDate": "2023-11-02", "orderNumber": "SMOKE-1", "requestId": f"smoke-order-{run}",
         "items": [{"name": f"Smoke Cashmere Crewneck {run}", "size": "M", "colour": "Grey", "price": 50, "currency": "USD"},
                   {"name": f"Smoke Linen Shirt {run}", "productUrl": f"https://shop-{run}.invalid/products/linen-shirt", "size": "L"}]}
_, made = adam.call("POST", "/api/orders/import", order, expect=200)
check(len(made["garments"]) == 2 and not any(g["duplicate"] for g in made["garments"]), "an order becomes one draft per item")
_, replay = adam.call("POST", "/api/orders/import", order, expect=200)
check([g["id"] for g in replay["garments"]] == [g["id"] for g in made["garments"]], "the same order request is answered once")
again = dict(order, requestId=f"smoke-order-again-{run}")
_, dupes = adam.call("POST", "/api/orders/import", again, expect=200)
check(all(g["duplicate"] for g in dupes["garments"]), "pieces already in the wardrobe aren't added again")
crew_id, shirt_id = made["garments"][0]["id"], made["garments"][1]["id"]
_, crew = adam.call("GET", f"/api/garments/{crew_id}", expect=200)
check(crew["status"] == "draft" and crew["size"] == "M" and any(e["kind"] == "note" for e in crew["identification"]["evidence"]),
      "an order draft keeps its size and purchase details")
_, shirt = adam.call("GET", f"/api/garments/{shirt_id}", expect=200)
check(shirt["identification"]["matchStatus"] == "confirmed", "a product link from the order counts as confirmed")
status, bad = adam.call("POST", "/api/orders/import", dict(order, requestId=f"smoke-bad-{run}", items=[{"name": "Tee", "productUrl": "http://127.0.0.1/admin"}]))
check(status == 400 and "product link" in bad["error"], "an order with a private link is refused")

for path, body in ((f"/api/garments/{crew_id}/listing/find", {"requestId": f"mum-{run}"}), (f"/api/garments/{crew_id}/listing/use", {}),
                   (f"/api/garments/{crew_id}/listing/use-photo", None)):
    mum.call("POST", path, body, expect=404)
check(True, "another account can't look up or change a garment's shop photos")
status, bad = adam.call("POST", "/api/garments/from-links", {"links": ["not a link"], "requestId": f"smoke-links-bad-{run}"})
check(status == 400, "a bad product link is refused")
_, linked = adam.call("POST", "/api/garments/from-links", {"links": [f"https://shop-{run}.invalid/products/wool-coat"], "requestId": f"smoke-links-{run}"}, expect=200)
check(len(linked["garments"]) == 1 and not linked["garments"][0]["duplicate"], "a product link becomes a draft")

deadline = time.time() + 90
while time.time() < deadline:
    _, crew = adam.call("GET", f"/api/garments/{crew_id}", expect=200)
    if crew["listingStatus"] not in ("searching", "none"):
        break
    time.sleep(3)
check(crew["listingStatus"] in ("question", "not-found"), f"with nothing to find, the lookup asks instead of guessing ({crew['listingStatus']})")
check(crew["imageSource"] == "photo" and not crew["listingImages"], "nothing unconfirmed is applied")
coat_id = linked["garments"][0]["id"]
deadline = time.time() + 60
while True:
    _, coat = adam.call("GET", f"/api/garments/{coat_id}", expect=200)
    if coat.get("sizeQuestion") or coat.get("size") or time.time() > deadline:
        break
    time.sleep(3)
if coat.get("category") and not coat.get("size"):
    check(bool(coat.get("sizeQuestion")), "a draft with no size asks what size it is")
    _, coat = adam.call("POST", f"/api/garments/{coat_id}/size", {"unsure": True}, expect=200)
    check(not coat.get("sizeQuestion"), "\"Not sure\" stops the size question")
for g in made["garments"] + linked["garments"]:
    adam.call("DELETE", f"/api/garments/{g['id']}?confirm=true", expect=204)

mcp_order = {"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {"name": "add_garments_from_order", "arguments": {
    "retailer": f"Cloakroom Smoke MCP {run}", "request_id": f"smoke-mcp-{run}", "items": [{"name": f"Smoke MCP Tee {run}", "size": "S"}]}}}
req = urllib.request.Request(BASE + "/mcp", data=json.dumps(mcp_order).encode(), method="POST",
                             headers={"Authorization": f"Bearer {token['token']}", "Content-Type": "application/json", "Accept": "application/json, text/event-stream"})
with urllib.request.urlopen(req, timeout=30) as r:
    text = r.read().decode()
check('"isError":true' not in text and "Unknown tool" not in text, "MCP add_garments_from_order succeeds")
check(f"Smoke MCP Tee {run}" in text, "MCP add_garments_from_order makes drafts")
_, drafts = adam.call("GET", "/api/garments?status=draft", expect=200)
drafts = drafts.get("garments", drafts) if isinstance(drafts, dict) else drafts
mcp_drafts = [g for g in drafts if g.get("name") == f"Smoke MCP Tee {run}"]
check(len(mcp_drafts) == 1, "the MCP order draft is in the review queue")
for g in mcp_drafts:
    adam.call("DELETE", f"/api/garments/{g['id']}?confirm=true", expect=204)

# Password reset: the admin makes a link, the person picks a new password, and every old session ends.
_, mum_me = mum.call("GET", "/api/me", expect=200)
mum.call("POST", f"/api/admin/accounts/{mum_me['id']}/reset-link", expect=403)
check(True, "only the admin can make reset links")
_, link = adam.call("POST", f"/api/admin/accounts/{mum_me['id']}/reset-link", expect=200)
check(link["url"].startswith(BASE) and "#/reset?token=" in link["url"], "the admin gets a reset link for this site")
reset_token = urllib.parse.unquote(link["url"].split("token=", 1)[1])
new_password = secrets.token_urlsafe(24)
resetter = Client()
_, reset = resetter.call("POST", "/api/auth/reset", {"token": reset_token, "password": new_password}, expect=200)
check(reset["id"] == mum_me["id"], "the reset signs that person in")
_, after = mum.call("GET", "/api/me", expect=200)
check(not after["signedIn"], "the reset signs them out everywhere else")
resetter.call("POST", "/api/auth/reset", {"token": reset_token, "password": secrets.token_urlsafe(24)}, expect=400)
check(True, "a reset link works once")
Client().call("POST", "/api/auth/signin", {"email": invite["email"], "password": mum_password}, expect=401)
check(True, "the old password no longer works")
Client().call("POST", "/api/auth/signin", {"email": invite["email"], "password": new_password}, expect=200)
check(True, "the new password works")

print("\nAll smoke checks passed.")
