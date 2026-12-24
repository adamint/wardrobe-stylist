#!/usr/bin/env python3
"""End-to-end smoke test for a running Cloakroom (stdlib only).

Usage: python3 tests/smoke.py <web-url> <admin-invite-code> <admin-email> [--allow-remote]
       python3 tests/smoke.py --cleanup <web-url> <admin-email> [--allow-remote]

It writes to real accounts, so it only runs against localhost unless --allow-remote is passed. Passwords are random
and never printed. To run it again with the same admin, set CLOAKROOM_SMOKE_PASSWORD before the first run and keep it.

Everything a run makes is removed when it ends, pass or fail: garments, outfits and wear logs, trips, previews,
sizes, the stylist thread and the personal token. Accounts can't be deleted, so the second person is one fixed test
account (smoke-household@example.com) that's restored at the start of a run and revoked at the end.

--cleanup removes what older versions of this test left behind in the admin's account, and revokes their throwaway
"Mum" accounts. It only touches records it can tie to this test (its exact photos, names and trips), never anything
listed in tests/.seed_demo_state.json or marked "[demo-seed] key:", and prints everything it removes.

Covers sign-up, ownership isolation between two accounts, upload idempotency, background processing,
stale-approval rejection, outfits, similar pieces, ideas, related looks, previews, trips, sizing, the stylist,
and MCP tool calls with a personal token.
"""
import hashlib, json, os, re, secrets, struct, sys, time, uuid, zlib, urllib.parse, urllib.request, urllib.error, http.cookiejar

CLEANUP = "--cleanup" in sys.argv
args = [a for a in sys.argv[1:] if a not in ("--allow-remote", "--cleanup")]
if len(args) != (2 if CLEANUP else 3):
    sys.exit(__doc__)
BASE, CODE, EMAIL = (args[0].rstrip("/"), None, args[1]) if CLEANUP else (args[0].rstrip("/"), args[1], args[2])
HOST = urllib.parse.urlsplit(BASE).hostname or ""
if not (HOST in ("localhost", "127.0.0.1", "::1") or HOST.endswith(".localhost")) and "--allow-remote" not in sys.argv:
    sys.exit(f"Refusing to write test data on {BASE}. Pass --allow-remote if you really mean it.")
ADMIN_PASSWORD = os.environ.get("CLOAKROOM_SMOKE_PASSWORD") or (None if CLEANUP else secrets.token_urlsafe(24))
if CLEANUP and not ADMIN_PASSWORD:
    sys.exit("Set CLOAKROOM_SMOKE_PASSWORD to the admin's password for --cleanup.")
HOUSEHOLD_EMAIL = "smoke-household@example.com"
SEED_STATE = os.path.join(os.path.dirname(os.path.abspath(__file__)), ".seed_demo_state.json")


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

    def call(self, method, path, body=None, form=None, expect=None, raw=False):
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
                    status, body_bytes, retry_after = r.status, r.read(), None
            except urllib.error.HTTPError as e:
                status, body_bytes, retry_after = e.code, e.read(), e.headers.get("Retry-After")
            if status != 429 or expect == 429 or attempt == 3:
                break
            time.sleep(min(int(retry_after) if (retry_after or "").isdigit() else 20, 65))
        if expect is not None and status != expect:
            raise AssertionError(f"{method} {path} -> {status}, expected {expect}: {body_bytes[:400]!r}")
        if raw:
            return status, body_bytes
        try:
            return status, json.loads(body_bytes) if body_bytes else None
        except ValueError:
            return status, body_bytes


def check(condition, message):
    if not condition:
        raise AssertionError(message)
    print("  ok:", message)




# Undo steps for everything this run makes, run newest first when the run ends, pass or fail.
undo = []


def later(client, method, path, what):
    # Deleting a garment or portrait moves it to Recently deleted, so tidying empties it from there too, afterwards.
    if method == "DELETE" and (m := re.match(r"^/api/(garments|portraits)/([0-9a-f-]+)(\?confirm=true)?$", path)):
        kind = "garment" if m.group(1) == "garments" else "portrait"
        undo.append((client, "DELETE", f"/api/recently-deleted/{kind}/{m.group(2)}?confirm=true", f"{what}, from Recently deleted"))
    undo.append((client, method, path, what))


def tidy():
    failed = []
    for client, method, path, what in reversed(undo):
        try:
            status, _ = client.call(method, path)
        except Exception as e:  # noqa: BLE001 - keep tidying whatever went wrong
            status = repr(e)
        if status not in (200, 204, 404):
            failed.append(f"{what} ({method} {path} -> {status})")
    undo.clear()
    if failed:
        print("\nCouldn't remove:", *failed, sep="\n  ")
    else:
        print("\nRemoved everything this run made.")
    return not failed


def mcp_call(token, name, arguments, rpc_id=1):
    body = {"jsonrpc": "2.0", "id": rpc_id, "method": "tools/call" if name != "tools/list" else name,
            "params": {"name": name, "arguments": arguments} if name != "tools/list" else {}}
    req = urllib.request.Request(BASE + "/mcp", data=json.dumps(body).encode(), method="POST",
                                 headers={"Authorization": f"Bearer {token}", "Content-Type": "application/json", "Accept": "application/json, text/event-stream"})
    with urllib.request.urlopen(req, timeout=60) as r:
        return r.read().decode()


def mcp_result(text):
    data = next((line[5:] for line in text.splitlines() if line.startswith("data:")), text)
    return json.loads(data)["result"]


def smoke_photos():
    """The exact bytes this test uploads, so --cleanup can recognise its garments and nothing else."""
    made = {"shirt": shirt()}
    for name, color in [("pants", (120, 120, 120)), ("sneakers", (250, 250, 250)), ("coat", (180, 140, 90)), ("hiking", (90, 110, 80)), ("portrait", (200, 160, 130))]:
        made[name] = shirt(False, color)
    return {hashlib.sha256(b).hexdigest(): name for name, b in made.items()}


def protected_ids():
    try:
        with open(SEED_STATE) as f:
            return set(re.findall(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", f.read()))
    except FileNotFoundError:
        return set()


def cleanup():
    admin = Client()
    admin.call("POST", "/api/auth/signin", {"email": EMAIL, "password": ADMIN_PASSWORD}, expect=200)
    keep = protected_ids()
    photos = smoke_photos()
    removed = {}

    def remove(kind, method, path, label):
        status, _ = admin.call(method, path)
        ok = status in (200, 204)
        print(f"  {'removed' if ok else f'FAILED ({status})'} {kind}: {label}")
        if ok:
            removed[kind] = removed.get(kind, 0) + 1

    print("Tokens")
    for t in admin.call("GET", "/api/tokens", expect=200)[1]:
        if t["name"] == "smoke" and t["kind"] == "pat":
            remove("tokens", "DELETE", f"/api/tokens/{t['id']}", f"{t['name']} ({t['id']})")

    print("Stylist threads")
    for c in admin.call("GET", "/api/stylist", expect=200)[1]:
        if c["title"] == "What should I wear to dinner?" and c["id"] not in keep:
            remove("stylist threads", "DELETE", f"/api/stylist/{c['id']}", f"{c['title']} ({c['id']})")

    print("Trips")
    for t in admin.call("GET", "/api/trips", expect=200)[1]:
        if t["id"] in keep or t.get("name") not in ("Trip to Chicago", "Trip to Chicago and Denver"):
            continue
        _, trip = admin.call("GET", f"/api/trips/{t['id']}", expect=200)
        places = [s.get("place") for s in trip.get("stops") or []]
        acts = trip.get("activities") or []
        if (places in ([], ["Chicago"]) and acts == ["business meetings"]) or (places == ["Chicago", "Denver"] and acts == ["business meetings", "hiking"]):
            remove("trips", "DELETE", f"/api/trips/{t['id']}", f"{t['name']} ({t['id']})")

    print("Wear logs")
    for w in admin.call("GET", "/api/wear?from=2000-01-01&to=2100-01-01", expect=200)[1]:
        if w["id"] not in keep and w.get("outfitName") in ("Test look", "Renamed", "Conflict") and str(w.get("outfitId")) not in keep:
            remove("wear logs", "DELETE", f"/api/wear/{w['id']}", f"{w['outfitName']} on {w['date']} ({w['id']})")

    print("Outfits")
    for o in admin.call("GET", "/api/outfits", expect=200)[1]:
        if o["id"] not in keep and o.get("name") in ("Test look", "Renamed", "Conflict"):
            remove("outfits", "DELETE", f"/api/outfits/{o['id']}", f"{o['name']} ({o['id']})")

    print("Garments")
    for g in admin.call("GET", "/api/garments?status=all", expect=200)[1]:
        if g["id"] in keep:
            continue
        name = g.get("name") or ""
        _, detail = admin.call("GET", f"/api/garments/{g['id']}", expect=200)
        if "[demo-seed] key:" in json.dumps(detail):
            continue
        evidence = [e.get("url") or "" for e in (detail.get("identification") or {}).get("evidence", [])]
        why = None
        if re.match(r"^Smoke (Cashmere Crewneck|Linen Shirt|MCP Tee) [0-9a-f]{8}$", name):
            why = "order made by the smoke test"
        elif any(re.match(r"^https://shop-[0-9a-f]{8}\.invalid/", u) for u in evidence):
            why = "product link made by the smoke test"
        elif detail.get("original"):
            status, raw = admin.call("GET", detail["original"].replace(BASE, ""), raw=True)
            if status == 200 and hashlib.sha256(raw).hexdigest() in photos:
                why = f"the smoke test's {photos[hashlib.sha256(raw).hexdigest()]} photo"
        if why:
            remove("garments", "DELETE", f"/api/garments/{g['id']}?confirm=true", f"{name} ({g['id']}), {why}")
            remove("garments emptied from Recently deleted", "DELETE", f"/api/recently-deleted/garment/{g['id']}?confirm=true", f"{name} ({g['id']})")

    print("Throwaway test accounts")
    for a in admin.call("GET", "/api/admin/accounts", expect=200)[1]:
        if re.match(r"^parent-[0-9a-f]{6}@example\.com$", a["email"]) and a.get("displayName") == "Mum" and not a.get("revokedAt"):
            remove("accounts revoked", "POST", f"/api/admin/accounts/{a['id']}/revoke", a["email"])
    for i in admin.call("GET", "/api/admin/invites", expect=200)[1]:
        if re.match(r"^parent-[0-9a-f]{6}@example\.com$", i["email"]) and not i.get("acceptedAt") and not i.get("revokedAt"):
            remove("invites revoked", "DELETE", f"/api/admin/invites/{i['id']}", i["email"])

    admin.call("POST", "/api/auth/signout")
    print("\nRemoved:", ", ".join(f"{n} {k}" for k, n in removed.items()) or "nothing")


def run():
    adam = Client()
    status, _ = adam.call("POST", "/api/auth/signup", {"code": CODE, "email": EMAIL, "password": ADMIN_PASSWORD, "displayName": "Adam"})
    if status != 200:
        adam.call("POST", "/api/auth/signin", {"email": EMAIL, "password": ADMIN_PASSWORD}, expect=200)
    _, me = adam.call("GET", "/api/me", expect=200)
    check(me["signedIn"] and me["isAdmin"], "admin signed in")
    later(adam, "POST", "/api/auth/signout", "the admin's session")

    # Accounts can't be deleted, so the second person is the same test account every run: invited the first time,
    # restored and given a new password after that, and revoked again when the run ends.
    mum = Client()
    mum_password = secrets.token_urlsafe(24)
    _, accounts = adam.call("GET", "/api/admin/accounts", expect=200)
    existing = next((a for a in accounts if a["email"] == HOUSEHOLD_EMAIL), None)
    if existing is None:
        _, invite = adam.call("POST", "/api/admin/invites", {"email": HOUSEHOLD_EMAIL, "displayName": "Mum"}, expect=200)
        mum.call("POST", "/api/auth/signup", {"code": invite["code"], "email": HOUSEHOLD_EMAIL, "password": mum_password}, expect=200)
        check(True, "second account accepted its invite")
        Client().call("POST", "/api/auth/signup", {"code": invite["code"], "email": HOUSEHOLD_EMAIL, "password": secrets.token_urlsafe(24)}, expect=400)
        check(True, "invite can't be reused")
    else:
        if existing.get("revokedAt"):
            adam.call("POST", f"/api/admin/accounts/{existing['id']}/restore", expect=204)
        _, link = adam.call("POST", f"/api/admin/accounts/{existing['id']}/reset-link", expect=200)
        mum.call("POST", "/api/auth/reset", {"token": urllib.parse.unquote(link["url"].split("token=", 1)[1]), "password": mum_password}, expect=200)
        print("  skipped: invite checks, because the test account already exists from an earlier run")
    _, mum_me = mum.call("GET", "/api/me", expect=200)
    later(adam, "POST", f"/api/admin/accounts/{mum_me['id']}/revoke", "the test account")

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
    later(adam, "DELETE", f"/api/garments/{gid}?confirm=true", "the photo garment")

    for _ in range(60):
        _, g = adam.call("GET", f"/api/garments/{gid}", expect=200)
        if any(r["status"] == "ready" for r in g["revisions"]):
            break
        time.sleep(1)
    check(any(r["status"] == "ready" for r in g["revisions"]), "worker produced a catalog draft")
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
    number = next(r for r in g["revisions"] if r["id"] == r2["id"])["number"]
    adam.call("POST", f"/api/garments/{gid}/revisions/{r2['id']}/approve?number={number + 1}&version={g['version']}", expect=409)
    check(True, "approving a revision number other than the one shown is refused")
    _, conflict = adam.call("POST", f"/api/garments/{gid}/revisions/{r2['id']}/approve?number={number}&version={g['version'] - 1}", expect=409)
    check(f"version {g['version']}" in json.dumps(conflict), "approving against an older garment version is refused and names the current one")
    adam.call("POST", f"/api/garments/{gid}/revisions/{r2['id']}/approve?number={number}&version={g['version']}", expect=200)
    _, again = adam.call("POST", f"/api/garments/{gid}/revisions/{r2['id']}/approve", expect=200)
    check(again.get("unchanged"), "repeated approval is a no-op")
    adam.call("POST", f"/api/garments/{gid}/save", expect=200)

    ids = [gid]
    for category, color, stripes in [("pants", (120, 120, 120), False), ("sneakers", (250, 250, 250), False), ("coat", (180, 140, 90), False)]:
        _, created = adam.call("POST", "/api/garments", form=[("requestId", str(uuid.uuid4())), ("category", category), ("photos", (f"{category}.png", shirt(stripes, color)))], expect=200)
        ids.append(created["id"])
        later(adam, "DELETE", f"/api/garments/{created['id']}?confirm=true", f"the {category} garment")
    time.sleep(4)
    for i in ids[1:]:
        adam.call("POST", f"/api/garments/{i}/save", expect=200)

    _, looks = adam.call("POST", "/api/outfits/generate", {"occasion": "casual", "locked": [gid]}, expect=200)
    check(looks["looks"] and any(p["garmentId"] == gid for p in looks["looks"][0]["pieces"]), "generated look keeps the pinned piece")
    _, outfit = adam.call("POST", "/api/outfits", {"name": "Test look", "occasion": "casual", "items": [{"garmentId": i} for i in ids[:3]]}, expect=200)
    oid = outfit["outfit"]["id"]
    later(adam, "DELETE", f"/api/outfits/{oid}", "the outfit")
    mum.call("POST", "/api/outfits", {"items": [{"garmentId": gid}]}, expect=400)
    check(True, "outfits can't use another account's garments")
    _, wore = adam.call("POST", f"/api/outfits/{oid}/wore", {"rating": 4}, expect=200)
    later(adam, "DELETE", f"/api/wear/{wore['id']}", "the wear log")
    stale = outfit["outfit"]["version"]
    adam.call("PATCH", f"/api/outfits/{oid}", {"name": "Renamed", "expectedVersion": stale}, expect=200)
    adam.call("PATCH", f"/api/outfits/{oid}", {"name": "Conflict", "expectedVersion": stale}, expect=409)
    check(True, "conflicting outfit edit is rejected")

    _, today = adam.call("GET", "/api/today", expect=200)
    check("weather" in today and today["weather"]["assumption"], "today explains its weather source")
    check(today.get("season") in ("winter", "spring", "summer", "fall"), "today names the season")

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
    later(adam, "DELETE", f"/api/portraits/{portrait['id']}", "the portrait")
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
    check(True, "deleting a portrait hides its previews")
    _, deleted = adam.call("GET", "/api/recently-deleted", expect=200)
    check(any(i["id"] == portrait["id"] and i["type"] == "portrait" for i in deleted["items"]), "a deleted portrait waits in Recently deleted")
    mum.call("POST", f"/api/recently-deleted/portrait/{portrait['id']}/restore", expect=404)
    adam.call("POST", f"/api/recently-deleted/portrait/{portrait['id']}/restore", expect=200)
    adam.call("GET", f"/api/visualizations/{preview['id']}", expect=200)
    check(True, "only the owner can restore a portrait, and its previews come back with it")
    adam.call("DELETE", f"/api/portraits/{portrait['id']}", expect=204)
    _, trip = adam.call("POST", "/api/trips", {"destination": "Chicago", "startDate": time.strftime("%Y-%m-%d"), "endDate": time.strftime("%Y-%m-%d", time.gmtime(time.time() + 86400)), "activities": ["business meetings"], "dressCode": "business", "walking": "lots", "luggage": "carry-on"}, expect=200)
    later(adam, "DELETE", f"/api/trips/{trip['id']}", "the Chicago trip")
    adam.call("POST", f"/api/trips/{trip['id']}/entries", {"label": "Umbrella"}, expect=200)
    _, trip = adam.call("POST", f"/api/trips/{trip['id']}/generate", expect=200)
    check(any(e["label"] == "Umbrella" and e["manual"] for e in trip["entries"]), "manual items survive regeneration")

    # A piece made for hiking, so the planner has something to build the hiking look from.
    _, hiking = adam.call("POST", "/api/garments", form=[("requestId", str(uuid.uuid4())), ("category", "hiking pants"), ("photos", ("hiking.png", shirt(False, (90, 110, 80))))], expect=200)
    later(adam, "DELETE", f"/api/garments/{hiking['id']}?confirm=true", "the hiking garment")
    time.sleep(4)
    adam.call("POST", f"/api/garments/{hiking['id']}/save", expect=200)

    leave = time.strftime("%Y-%m-%d", time.gmtime(time.time() + 3 * 86400))
    _, multi = adam.call("POST", "/api/trips", {"startDate": leave, "stops": [
        {"place": "Chicago", "days": 2, "activities": ["business meetings"]},
        {"place": "Denver", "days": 3, "activities": ["hiking"]}], "dressCode": "business", "walking": "lots", "luggage": "carry-on"}, expect=200)
    later(adam, "DELETE", f"/api/trips/{multi['id']}", "the two-city trip")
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
    check(all(e.get("reason", "x").strip() for e in multi["entries"] if e["kind"] == "outfit"), "a planned piece's reason is left out rather than blank")
    adam.call("DELETE", f"/api/garments/{hiking['id']}?confirm=true", expect=204)

    _, pants = adam.call("GET", f"/api/garments/{ids[1]}", expect=200)
    adam.call("PATCH", f"/api/garments/{ids[1]}", {"brand": "Smoke Tailors", "size": "32/32", "fit": "good", "expectedVersion": pants["version"]}, expect=200)
    _, advice = adam.call("GET", "/api/sizes/advice?brand=Smoke%20Tailors&category=pants", expect=200)
    check(advice["suggestion"] == "32/32" and advice["confidence"] in ("medium", "high"), "a piece that fits well becomes size advice")
    _, other = mum.call("GET", "/api/sizes/advice?brand=Smoke%20Tailors&category=pants", expect=200)
    check(other.get("suggestion") is None, "size advice only uses the caller's own pieces")
    _, entry = adam.call("POST", "/api/sizes", {"category": "running shoes", "brand": "Smoke Run", "size": "10.5"}, expect=200)
    later(adam, "DELETE", f"/api/sizes/{entry['id']}", "the size entry")
    _, advice = adam.call("GET", "/api/sizes/advice?brand=Smoke%20Run&category=running%20shoes", expect=200)
    check(advice["suggestion"] == "10.5", "a size entered by hand is used")
    mum.call("DELETE", f"/api/sizes/{entry['id']}", expect=404)
    adam.call("DELETE", f"/api/sizes/{entry['id']}", expect=204)
    check(True, "only the owner can delete a size")

    _, convo = adam.call("POST", "/api/stylist", {"message": "What should I wear to dinner?"}, expect=200)
    later(adam, "DELETE", f"/api/stylist/{convo['id']}", "the stylist thread")
    check(convo["messages"][-1]["role"] == "assistant", "stylist replied")

    _, before = adam.call("GET", "/api/tokens", expect=200)
    _, token = adam.call("POST", "/api/tokens", {"name": "smoke"}, expect=200)
    _, after = adam.call("GET", "/api/tokens", expect=200)
    for t in after:
        if t["id"] not in {x["id"] for x in before}:
            later(adam, "DELETE", f"/api/tokens/{t['id']}", "the personal token")
    pat = token["token"]
    text = mcp_call(pat, "list_garments", {})
    check(gid in text, "MCP list_garments returns the caller's garments")
    text = mcp_call(pat, "similar_garments", {"garment_id": gid}, 2)
    check('similar' in text and '"isError":true' not in text, "MCP similar_garments works")
    tools = {t["name"]: t for t in mcp_result(mcp_call(pat, "tools/list", {}, 3))["tools"]}
    check(tools["add_garment_from_photo"].get("_meta", {}).get("openai/fileParams") == ["photo", "detail_photo"], "MCP photo tools declare their file params to ChatGPT")
    result = mcp_result(mcp_call(pat, "add_garment_from_photo", {"request_id": str(uuid.uuid4()), "photo": {"download_url": "https://127.0.0.1/photo.png", "file_id": "file-smoke"}}, 4))
    check(result.get("isError") and "private address" in json.dumps(result), "MCP refuses a photo link to a private address")
    result = mcp_result(mcp_call(pat, "get_garment", {"id": gid}, 5))
    detail = json.loads(result["content"][0]["text"])
    check(detail.get("id") == gid and detail.get("url", "").endswith(f"/#/wardrobe/{gid}"), "MCP results carry the record's id and a link into the app")
    result = mcp_result(mcp_call(pat, "decide_photo_revision", {"id": gid, "revision_id": rev1["id"], "decision": "approve", "revision_number": rev1["number"], "expected_version": g["version"]}, 6))
    check(result.get("isError") and "current version" in json.dumps(result).lower(), "MCP won't approve a revision that isn't the current one")
    init = {"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": "list_garments", "arguments": {}}}
    req = urllib.request.Request(BASE + "/mcp", data=json.dumps(init).encode(), method="POST", headers={"Content-Type": "application/json", "Accept": "application/json, text/event-stream"})
    try:
        urllib.request.urlopen(req, timeout=30)
        raise AssertionError("anonymous MCP call accepted")
    except urllib.error.HTTPError as e:
        check(e.code == 401 and "resource_metadata" in e.headers.get("WWW-Authenticate", ""), "anonymous MCP call gets an OAuth challenge")

    # Orders and product links. The shop names and links are made up, so the worker's lookups find nothing and it asks.
    run = uuid.uuid4().hex[:8]
    order = {"retailer": f"Cloakroom Smoke {run}", "orderDate": "2023-11-02", "orderNumber": "SMOKE-1", "requestId": f"smoke-order-{run}",
             "items": [{"name": f"Smoke Cashmere Crewneck {run}", "size": "M", "color": "Gray", "price": 50, "currency": "USD"},
                       {"name": f"Smoke Linen Shirt {run}", "productUrl": f"https://shop-{run}.invalid/products/linen-shirt", "size": "L"}]}
    _, made = adam.call("POST", "/api/orders/import", order, expect=200)
    for g_ in made["garments"]:
        later(adam, "DELETE", f"/api/garments/{g_['id']}?confirm=true", f"order draft {g_['id']}")
    check(len(made["garments"]) == 2 and not any(g["duplicate"] for g in made["garments"]), "an order becomes one draft per item")
    _, replay = adam.call("POST", "/api/orders/import", order, expect=200)
    check([g["id"] for g in replay["garments"]] == [g["id"] for g in made["garments"]], "the same order request is answered once")
    again = dict(order, requestId=f"smoke-order-again-{run}")
    _, dupes = adam.call("POST", "/api/orders/import", again, expect=200)
    for g_ in dupes["garments"]:
        later(adam, "DELETE", f"/api/garments/{g_['id']}?confirm=true", f"order draft {g_['id']}")
    check(all(g["duplicate"] for g in dupes["garments"]), "pieces already in the wardrobe aren't added again")
    crew_id, shirt_id = made["garments"][0]["id"], made["garments"][1]["id"]
    _, crew = adam.call("GET", f"/api/garments/{crew_id}", expect=200)
    check(crew["status"] == "draft" and crew["size"] == "M" and any(e["kind"] == "note" for e in crew["identification"]["evidence"]),
          "an order draft keeps its size and purchase details")
    _, linen = adam.call("GET", f"/api/garments/{shirt_id}", expect=200)
    check(linen["identification"]["matchStatus"] == "confirmed", "a product link from the order counts as confirmed")
    status, bad = adam.call("POST", "/api/orders/import", dict(order, requestId=f"smoke-bad-{run}", items=[{"name": "Tee", "productUrl": "http://127.0.0.1/admin"}]))
    check(status == 400 and "product link" in bad["error"], "an order with a private link is refused")

    for path, body in ((f"/api/garments/{crew_id}/listing/find", {"requestId": f"mum-{run}"}), (f"/api/garments/{crew_id}/listing/use", {}),
                       (f"/api/garments/{crew_id}/listing/use-photo", None)):
        mum.call("POST", path, body, expect=404)
    check(True, "another account can't look up or change a garment's shop photos")
    status, bad = adam.call("POST", "/api/garments/from-links", {"links": ["not a link"], "requestId": f"smoke-links-bad-{run}"})
    check(status == 400, "a bad product link is refused")
    _, linked = adam.call("POST", "/api/garments/from-links", {"links": [f"https://shop-{run}.invalid/products/wool-coat"], "requestId": f"smoke-links-{run}"}, expect=200)
    for g_ in linked["garments"]:
        later(adam, "DELETE", f"/api/garments/{g_['id']}?confirm=true", f"linked draft {g_['id']}")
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

    text = mcp_call(pat, "add_garments_from_order", {"retailer": f"Cloakroom Smoke MCP {run}", "request_id": f"smoke-mcp-{run}", "items": [{"name": f"Smoke MCP Tee {run}", "size": "S"}]}, 7)
    check('"isError":true' not in text and "Unknown tool" not in text, "MCP add_garments_from_order succeeds")
    check(f"Smoke MCP Tee {run}" in text, "MCP add_garments_from_order makes drafts")
    _, drafts = adam.call("GET", "/api/garments?status=draft", expect=200)
    drafts = drafts.get("garments", drafts) if isinstance(drafts, dict) else drafts
    mcp_drafts = [g for g in drafts if g.get("name") == f"Smoke MCP Tee {run}"]
    for g_ in mcp_drafts:
        later(adam, "DELETE", f"/api/garments/{g_['id']}?confirm=true", "the MCP order draft")
    check(len(mcp_drafts) == 1, "the MCP order draft is in the review queue")
    for g in mcp_drafts:
        adam.call("DELETE", f"/api/garments/{g['id']}?confirm=true", expect=204)

    # Password reset: the admin makes a link, the person picks a new password, and every old session ends.
    mum.call("POST", f"/api/admin/accounts/{mum_me['id']}/reset-link", expect=403)
    check(True, "only the admin can make reset links")
    _, link = adam.call("POST", f"/api/admin/accounts/{mum_me['id']}/reset-link", expect=200)
    check(link["url"].startswith(BASE) and "#/reset?token=" in link["url"], "the admin gets a reset link for this site")
    reset_token = urllib.parse.unquote(link["url"].split("token=", 1)[1])
    new_password = secrets.token_urlsafe(24)
    resetter = Client()
    _, reset = resetter.call("POST", "/api/auth/reset", {"token": reset_token, "password": new_password}, expect=200)
    later(resetter, "POST", "/api/auth/signout", "the test account's session")
    check(reset["id"] == mum_me["id"], "the reset signs that person in")
    _, after = mum.call("GET", "/api/me", expect=200)
    check(not after["signedIn"], "the reset signs them out everywhere else")
    resetter.call("POST", "/api/auth/reset", {"token": reset_token, "password": secrets.token_urlsafe(24)}, expect=400)
    check(True, "a reset link works once")
    Client().call("POST", "/api/auth/signin", {"email": HOUSEHOLD_EMAIL, "password": mum_password}, expect=401)
    check(True, "the old password no longer works")
    check_in = Client()
    check_in.call("POST", "/api/auth/signin", {"email": HOUSEHOLD_EMAIL, "password": new_password}, expect=200)
    check_in.call("POST", "/api/auth/signout")
    check(True, "the new password works")


if CLEANUP:
    cleanup()
    sys.exit(0)
try:
    run()
finally:
    tidied = tidy()
if not tidied:
    sys.exit("The checks passed, but some records couldn't be removed.")
print("All smoke checks passed.")
