#!/usr/bin/env python3
"""Seed a running Cloakroom with a realistic mocked family wardrobe (stdlib only).

Usage: python3 tests/seed_demo.py <web-url> <admin-invite-code> <admin-email> [--allow-remote] [--reset]

The password comes from CLOAKROOM_SMOKE_PASSWORD, like tests/smoke.py. The admin signs in (or signs up with the
invite code), then invites Mum (mum@example.com) and Dad (dad@example.com) through the household invite flow.
All three accounts use the same password.

Each person gets 35-50 pieces with generated photos and labels, saved outfits, wear history with ratings, sizes,
colour preferences, trips with packing suggestions, reusable packing lists and a share between family members.
A few pieces stay in Review as drafts, one of them asking "Which one is yours?".

Everything it creates carries the [demo-seed] marker (in notes) or a fixed request id, so running it again skips
what already exists. Packing lists have neither, so the IDs of the lists it makes are kept in
tests/.seed_demo_state.json (per account ID, so it survives the app changing port). The same file records which finishing steps have landed on
each piece and trip (labels, receipt, packing suggestions, applied list), so a rerun only completes what an
interrupted run missed and never puts back a label, receipt or checklist item someone changed or removed. --reset deletes only records with that provenance and leaves
everything else alone, including packing lists it has no record of. It doesn't change style profiles: the colours and
measurements it added stay, because the API replaces the whole list and can't tell them from the person's own.
Accounts can't be deleted through the API, so Mum and Dad stay.

Garments with a brand get a normal shop search, so the worker may look up retailer sites the way it does for any
real piece. It only runs against localhost unless --allow-remote is passed.
"""
import json, os, struct, sys, time, uuid, zlib, urllib.parse, urllib.request, urllib.error, http.cookiejar
from datetime import date, timedelta

flags = {a for a in sys.argv[1:] if a.startswith("--")}
args = [a for a in sys.argv[1:] if not a.startswith("--")]
if len(args) != 3 or flags - {"--allow-remote", "--reset"}:
    sys.exit(__doc__)
BASE, CODE, EMAIL = args[0].rstrip("/"), args[1], args[2]
RESET = "--reset" in flags
HOST = urllib.parse.urlsplit(BASE).hostname or ""
if not (HOST in ("localhost", "127.0.0.1", "::1") or HOST.endswith(".localhost")) and "--allow-remote" not in flags:
    sys.exit(f"Refusing to seed demo data on {BASE}. Pass --allow-remote if you really mean it.")
PASSWORD = os.environ.get("CLOAKROOM_SMOKE_PASSWORD")
if not PASSWORD or len(PASSWORD) < 10:
    sys.exit("Set CLOAKROOM_SMOKE_PASSWORD (10+ characters). The seeded accounts all use it.")

MARK = "[demo-seed]"
TODAY = date.today()
skipped = []
STATE_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), ".seed_demo_state.json")


def log(*parts):
    print(*parts, flush=True)


def load_state():
    try:
        with open(STATE_PATH) as f:
            return json.load(f)
    except FileNotFoundError:
        return {}


STATE = load_state()


def save_state():
    with open(STATE_PATH, "w") as f:
        json.dump(STATE, f, indent=2, sort_keys=True)


def state_for(client):
    """What this script created for one account, recorded by ID. Keyed by the account ID, which is unique per
    database, so the record survives the app moving to another port. Older "<url>|<account>" entries are folded in."""
    account = str(client.account)
    if account not in STATE:
        merged = {}
        for key in sorted(k for k in STATE if k.endswith(f"|{account}")):
            for section, values in STATE.pop(key).items():
                merged.setdefault(section, {}).update(values)
        STATE[account] = merged
        if merged:
            save_state()
    return STATE[account]


# ---------------------------------------------------------------------------------------------------------------
# HTTP


class Client:
    def __init__(self, name):
        self.name = name
        self.jar = http.cookiejar.CookieJar()
        self.opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(self.jar))
        self.account = None
        self.token = None

    def call(self, method, path, body=None, form=None, expect=None, headers=None):
        hdrs = {"X-Cloakroom": "1", **(headers or {})}
        if self.account:
            hdrs["X-Cloakroom-Account"] = self.account
        if self.token:
            hdrs["Authorization"] = f"Bearer {self.token}"
        data = None
        if form is not None:
            boundary = uuid.uuid4().hex
            parts = []
            for name, value in form:
                if isinstance(value, tuple):
                    filename, content = value
                    parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"; filename="{filename}"\r\nContent-Type: image/png\r\n\r\n'.encode() + content + b"\r\n")
                else:
                    parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="{name}"\r\n\r\n{value}\r\n'.encode())
            data = b"".join(parts) + f"--{boundary}--\r\n".encode()
            hdrs["Content-Type"] = f"multipart/form-data; boundary={boundary}"
        elif body is not None:
            data = json.dumps(body).encode()
            hdrs["Content-Type"] = "application/json"
        for attempt in range(6):
            req = urllib.request.Request(BASE + path, data=data, method=method, headers=hdrs)
            try:
                with self.opener.open(req, timeout=90) as r:
                    status, raw = r.status, r.read()
            except urllib.error.HTTPError as e:
                status, raw = e.code, e.read()
            if status == 429 and attempt < 5:
                time.sleep(5 * (attempt + 1))
                continue
            break
        if expect is not None and status not in (expect if isinstance(expect, tuple) else (expect,)):
            raise AssertionError(f"[{self.name}] {method} {path} -> {status}, expected {expect}: {raw[:400]!r}")
        try:
            return status, json.loads(raw) if raw else None
        except ValueError:
            return status, raw

    def get(self, path):
        return self.call("GET", path, expect=200)[1]


# ---------------------------------------------------------------------------------------------------------------
# Garment drawings: simple silhouettes filled with a colour and pattern, outlined, on a warm backdrop.

W, H = 320, 400


def png(width, height, pixels):
    rows = b"".join(b"\x00" + bytes(pixels[y * width * 3:(y + 1) * width * 3]) for y in range(height))
    chunk = lambda t, d: struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d) & 0xFFFFFFFF)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(rows, 6)) + chunk(b"IEND", b"")


def R(x0, y0, x1, y1, paint="main"):
    return ("rect", (x0, y0, x1, y1), paint)


def E(cx, cy, rx, ry, paint="main"):
    return ("ell", (cx, cy, rx, ry), paint)


def P(points, paint="main"):
    return ("poly", points, paint)


def RING(cx, cy, rx, ry, t, paint="main"):
    return ("ring", (cx, cy, rx, ry, t), paint)


def mirror(points):
    return [(W - x, y) for x, y in points]


def both(points, paint="main"):
    return [P(points, paint), P(mirror(points), paint)]


def inside(kind, geo, x, y):
    if kind == "rect":
        x0, y0, x1, y1 = geo
        return x0 <= x < x1 and y0 <= y < y1
    if kind == "ell":
        cx, cy, rx, ry = geo
        return ((x - cx) / rx) ** 2 + ((y - cy) / ry) ** 2 <= 1
    if kind == "ring":
        cx, cy, rx, ry, t = geo
        d = ((x - cx) / rx) ** 2 + ((y - cy) / ry) ** 2
        return d <= 1 and ((x - cx) / max(1, rx - t)) ** 2 + ((y - cy) / max(1, ry - t)) ** 2 >= 1
    hit = False
    n = len(geo)
    for i in range(n):
        x1, y1 = geo[i]
        x2, y2 = geo[(i + 1) % n]
        if (y1 > y) != (y2 > y) and x < (x2 - x1) * (y - y1) / (y2 - y1) + x1:
            hit = not hit
    return hit


def bbox(kind, geo):
    if kind == "rect":
        return geo
    if kind in ("ell", "ring"):
        cx, cy, rx, ry = geo[:4]
        return cx - rx, cy - ry, cx + rx + 1, cy + ry + 1
    xs, ys = [p[0] for p in geo], [p[1] for p in geo]
    return min(xs), min(ys), max(xs) + 1, max(ys) + 1


def torso(top=90, bottom=360, left=95, right=225, sleeve="short", neck="crew"):
    shapes = [R(left, top, right, bottom)]
    if sleeve == "short":
        shapes += both([(left + 5, top), (left - 55, top + 55), (left - 30, top + 85), (left, top + 60)])
    elif sleeve == "long":
        shapes += both([(left + 5, top), (left - 40, top + 40), (left - 60, bottom - 40), (left - 30, bottom - 35), (left, top + 80)])
    elif sleeve == "cap":
        shapes += both([(left + 5, top), (left - 25, top + 30), (left, top + 45)])
    if neck == "crew":
        shapes.append(E(W / 2, top, 28, 16, "bg"))
    elif neck == "v":
        shapes.append(P([(W / 2 - 26, top - 1), (W / 2 + 26, top - 1), (W / 2, top + 45)], "bg"))
    return shapes


def legs(top=70, bottom=380, waist=(100, 220), hem=46, gap=8, length=None):
    bottom = length or bottom
    l, r = waist
    mid = W / 2
    return [R(l, top, r, top + 22, "dark"),
            P([(l, top + 22), (mid - gap / 2, top + 22), (mid - gap / 2, top + 80), (mid - gap / 2 - 4, bottom), (l - 6 + 0, bottom), (l - 4, top + 60)]),
            P(mirror([(l, top + 22), (mid - gap / 2, top + 22), (mid - gap / 2, top + 80), (mid - gap / 2 - 4, bottom), (l - 6 + 0, bottom), (l - 4, top + 60)]))]


def shoe(boot=False, sole="light", sleek=False, strappy=False):
    if strappy:
        return [R(45, 290, 285, 312, "light"), R(85, 240, 108, 290), R(150, 232, 173, 290), R(215, 240, 238, 290), R(70, 244, 255, 262)]
    if boot:
        body = [(60, 300), (62, 110), (150, 110), (152, 215), (235, 240), (278, 262), (282, 300)]
    elif sleek:
        body = [(42, 300), (46, 215), (90, 205), (130, 215), (165, 230), (235, 248), (280, 272), (284, 300)]
    else:
        body = [(42, 300), (46, 185), (82, 175), (118, 188), (150, 215), (225, 232), (268, 248), (285, 275), (285, 300)]
    return [P(body), R(36, 300, 292, 300 + (10 if sleek else 24), sole)]


SHAPES = {
    "tee": lambda: torso(),
    "tank": lambda: torso(sleeve="none", neck="v") + [E(W / 2, 92, 38, 30, "bg")],
    "longsleeve": lambda: torso(sleeve="long"),
    "jumper": lambda: torso(sleeve="long") + [R(95, 340, 225, 360, "dark"), R(35, 305, 68, 320, "dark"), R(252, 305, 285, 320, "dark")],
    "cardigan": lambda: torso(sleeve="long", neck="v") + [R(158, 135, 162, 360, "dark")] + [E(170, y, 4, 4, "light") for y in (160, 200, 240, 280, 320)],
    "shirt": lambda: torso(sleeve="long", neck="none") + [P([(130, 80), (160, 120), (150, 132), (118, 95)], "light"), P([(190, 80), (160, 120), (170, 132), (202, 95)], "light"), R(158, 120, 162, 360, "dark")] + [E(166, y, 3, 3, "light") for y in (150, 190, 230, 270, 310)],
    "polo": lambda: torso(neck="none") + [P([(132, 82), (160, 115), (150, 125), (120, 95)], "light"), P([(188, 82), (160, 115), (170, 125), (200, 95)], "light"), R(155, 105, 165, 165, "dark")] + [E(160, y, 3, 3, "light") for y in (125, 150)],
    "hoodie": lambda: [E(W / 2, 90, 48, 42)] + torso(sleeve="long", top=110) + [E(W / 2, 98, 26, 26, "dark"), P([(115, 270), (205, 270), (215, 330), (105, 330)], "alt"), R(150, 125, 154, 190, "light"), R(166, 125, 170, 190, "light")],
    "jacket": lambda: torso(sleeve="long", neck="v", bottom=340) + [R(158, 135, 162, 340, "dark"), R(110, 260, 145, 268, "dark"), R(175, 260, 210, 268, "dark")],
    "blazer": lambda: torso(sleeve="long", neck="none", bottom=345) + [P([(130, 82), (160, 82), (160, 230), (120, 140)], "light"), P([(190, 82), (160, 82), (160, 230), (200, 140)], "light"), P([(138, 90), (160, 230), (126, 140)], "dark"), P([(182, 90), (160, 230), (194, 140)], "dark"), E(166, 260, 4, 4, "light"), E(166, 295, 4, 4, "light")],
    "suit": lambda: torso(sleeve="long", neck="none", bottom=340) + [P([(130, 82), (190, 82), (160, 240)], (246, 246, 246)), P([(154, 95), (166, 95), (170, 225), (160, 240), (150, 225)], "alt"), P([(130, 82), (160, 240), (118, 140)], "dark"), P([(190, 82), (160, 240), (202, 140)], "dark"), E(166, 270, 4, 4, "light"), R(110, 255, 140, 262, "dark")],
    "coat": lambda: torso(sleeve="long", neck="none", top=60, bottom=390, left=92, right=228) + [P([(128, 52), (160, 52), (160, 200), (112, 110)], "dark"), P([(192, 52), (160, 52), (160, 200), (208, 110)], "dark"), R(158, 200, 162, 390, "dark")] + [E(x, y, 5, 5, "light") for x in (140, 180) for y in (230, 280, 330)],
    "parka": lambda: [E(W / 2, 70, 52, 42, "dark")] + torso(sleeve="long", top=90, bottom=385) + [R(157, 110, 163, 385, "light"), R(105, 250, 150, 300, "dark"), R(170, 250, 215, 300, "dark"), R(92, 180, 228, 186, "dark")],
    "rain": lambda: [E(W / 2, 72, 44, 36)] + torso(sleeve="long", top=92, bottom=360) + [R(157, 110, 163, 360, "dark"), P([(110, 230), (140, 230), (145, 300), (112, 300)], "dark")],
    "jersey": lambda: torso(sleeve="short", neck="none", left=100, right=220, bottom=330) + [R(157, 84, 163, 330, "light"), R(100, 180, 220, 210, "alt"), R(100, 300, 220, 330, "dark")],
    "trousers": lambda: legs(),
    "chinos": lambda: legs() + [R(112, 98, 138, 102, "dark"), R(182, 98, 208, 102, "dark")],
    "jeans": lambda: legs() + [P([(112, 95), (140, 95), (140, 130)], "dark"), P([(208, 95), (180, 95), (180, 130)], "dark"), R(128, 70, 131, 92, "light"), R(189, 70, 192, 92, "light")],
    "sweatpants": lambda: legs(hem=40) + [R(100, 355, 152, 380, "dark"), R(168, 355, 220, 380, "dark"), R(150, 70, 153, 110, "light"), R(167, 70, 170, 110, "light")],
    "leggings": lambda: legs(waist=(112, 208), gap=4),
    "shorts": lambda: legs(length=240, top=110) + [R(100, 226, 152, 240, "dark"), R(168, 226, 220, 240, "dark")],
    "bib": lambda: [R(118, 50, 132, 120, "dark"), R(188, 50, 202, 120, "dark")] + legs(length=270, top=110, waist=(108, 212)) + [R(100, 250, 152, 270, "alt"), R(168, 250, 220, 270, "alt")],
    "skirt": lambda: [R(112, 80, 208, 100, "dark"), P([(112, 100), (208, 100), (250, 330), (70, 330)])],
    "dress": lambda: [R(132, 60, 138, 100, "dark"), R(182, 60, 188, 100, "dark"), P([(125, 95), (195, 95), (190, 190), (130, 190)]), P([(130, 190), (190, 190), (255, 380), (65, 380)]), R(128, 186, 192, 196, "dark")],
    "swimsuit": lambda: [R(130, 60, 138, 110, "dark"), R(182, 60, 190, 110, "dark"), P([(122, 105), (198, 105), (205, 250), (175, 320), (145, 320), (115, 250)])],
    "trunks": lambda: legs(length=220, top=110) + [R(150, 110, 153, 160, "light"), R(167, 110, 170, 160, "light")],
    "tie": lambda: [P([(150, 40), (170, 40), (176, 60), (144, 60)], "dark"), P([(146, 60), (174, 60), (192, 330), (160, 370), (128, 330)])],
    "belt": lambda: [R(20, 180, 250, 220), RING(270, 200, 26, 30, 7, (200, 190, 150)), R(240, 196, 280, 204, (200, 190, 150))] + [E(x, 200, 4, 4, "dark") for x in (60, 90, 120)],
    "watch": lambda: [R(132, 30, 188, 160), R(132, 240, 188, 370), E(W / 2, 200, 62, 62, (200, 200, 205)), E(W / 2, 200, 50, 50, "main"), R(158, 160, 162, 200, (250, 250, 250)), R(160, 198, 196, 202, (250, 250, 250))],
    "sunglasses": lambda: [E(105, 200, 62, 46), E(215, 200, 62, 46), R(160, 182, 160 + 1, 186), R(150, 180, 170, 188, "dark"), R(25, 176, 48, 184, "dark"), R(272, 176, 295, 184, "dark")],
    "hat": lambda: [E(W / 2, 270, 150, 34), P([(95, 270), (110, 150), (160, 130), (210, 150), (225, 270)]), R(100, 236, 220, 256, "dark")],
    "cap": lambda: [E(W / 2, 230, 92, 82), R(60, 230, 270, 320, "bg"), P([(150, 220), (300, 230), (290, 250), (150, 242)], "dark"), E(W / 2, 150, 8, 6, "dark")],
    "beanie": lambda: [E(W / 2, 220, 100, 110), R(50, 230, 270, 340, "bg"), R(62, 220, 258, 280, "dark"), E(W / 2, 105, 28, 26, "alt")],
    "scarf": lambda: [P([(120, 40), (200, 40), (200, 330), (120, 330)])] + [R(x, 330, x + 6, 360, "main") for x in range(122, 200, 12)],
    "gloves": lambda: [R(70, 200, 150, 320), R(70, 140, 86, 200), R(90, 120, 106, 200), R(110, 125, 126, 200), R(130, 140, 146, 200), P([(150, 260), (175, 220), (185, 230), (150, 290)]), R(65, 320, 155, 345, "dark"),
                       R(170, 200, 250, 320), R(170, 140, 186, 200), R(190, 120, 206, 200), R(210, 125, 226, 200), R(230, 140, 246, 200), R(165, 320, 255, 345, "dark")],
    "necklace": lambda: [RING(W / 2, 170, 105, 130, 6), R(40, 30, 280, 110, "bg"), E(W / 2, 312, 16, 20), E(W / 2, 312, 8, 10, "light")],
    "bracelet": lambda: [RING(W / 2, 200, 100, 70, 14)] + [E(W / 2 + 100 * c, 200 + 70 * s, 9, 9, "alt") for c, s in ((0.0, 1.0), (0.7, 0.7), (-0.7, 0.7), (1.0, 0.0), (-1.0, 0.0))],
    "earrings": lambda: [RING(110, 180, 42, 42, 8), RING(210, 180, 42, 42, 8), E(110, 236, 9, 9, "alt"), E(210, 236, 9, 9, "alt"), E(110, 132, 6, 6, "dark"), E(210, 132, 6, 6, "dark")],
    "socks": lambda: [s for dx in (0, 115) for s in (P([(50 + dx, 50), (108 + dx, 50), (108 + dx, 255), (160 + dx, 300), (150 + dx, 340), (80 + dx, 330), (50 + dx, 285)]), R(50 + dx, 50, 108 + dx, 78, "dark"))],
    "sneakers": lambda: shoe() + [R(110, 200, 128, 204, "light"), R(122, 212, 142, 216, "light"), R(60, 250, 200, 256, "dark")],
    "runners": lambda: shoe(sole="alt") + [P([(90, 270), (200, 228), (210, 244), (100, 286)], "alt")],
    "boots": lambda: shoe(boot=True, sole="dark") + [R(62, 110, 150, 124, "dark")],
    "hikers": lambda: shoe(boot=True, sole="dark") + [R(62, 230, 150, 250, "alt")] + [R(130, y, 175, y + 5, "light") for y in (140, 165, 190)],
    "oxfords": lambda: shoe(sleek=True, sole="dark") + [P([(130, 215), (165, 230), (160, 240), (125, 225)], "dark"), R(220, 246, 226, 270, "dark")],
    "loafers": lambda: shoe(sleek=True, sole="dark") + [R(120, 228, 175, 238, "dark")],
    "heels": lambda: [P([(60, 300), (70, 260), (140, 250), (230, 170), (265, 175), (265, 200), (240, 205), (240, 300)]), R(240, 200, 252, 320, "dark")],
    "sandals": lambda: shoe(strappy=True),
    "bag": lambda: [RING(W / 2, 150, 70, 70, 10, "dark"), R(70, 150, 250, 340), R(70, 150, 250, 172, "dark")],
}

COLOURS = {
    "white": (244, 244, 240), "off-white": (236, 230, 214), "cream": (232, 222, 196), "ecru": (226, 214, 188), "beige": (214, 196, 160),
    "khaki": (190, 172, 124), "camel": (190, 146, 92), "tan": (196, 150, 104), "brown": (110, 72, 44), "dark brown": (78, 50, 32),
    "black": (30, 30, 32), "charcoal": (62, 64, 70), "grey": (140, 142, 146), "light grey": (196, 198, 200), "heather grey": (168, 166, 162),
    "navy": (30, 42, 82), "indigo": (46, 58, 110), "blue": (48, 96, 180), "light blue": (156, 192, 226), "denim blue": (92, 124, 168),
    "sky blue": (120, 176, 220), "teal": (24, 120, 128), "green": (54, 120, 72), "olive": (98, 102, 52), "forest green": (34, 76, 52), "sage": (160, 176, 140),
    "burgundy": (112, 28, 44), "red": (196, 40, 44), "rust": (176, 82, 44), "orange": (232, 116, 40), "mustard": (210, 168, 40), "yellow": (240, 210, 70),
    "pink": (232, 168, 184), "blush": (236, 196, 192), "lavender": (180, 164, 210), "purple": (98, 60, 140), "gold": (212, 176, 80), "silver": (190, 192, 198),
    "coral": (240, 120, 100), "tortoiseshell": (120, 76, 40), "stone": (200, 192, 176),
}


def paint_fn(pattern, main, alt):
    if pattern in ("striped", "breton stripe", "pinstripe"):
        w = 3 if pattern == "pinstripe" else 10
        period = 22 if pattern == "pinstripe" else 20
        return lambda x, y: alt if (y % period) < (w if pattern != "pinstripe" else 2) else main
    if pattern == "vertical stripe":
        return lambda x, y: alt if (x % 16) < 6 else main
    if pattern in ("check", "plaid", "gingham", "tartan"):
        size = 14 if pattern == "gingham" else 26
        def f(x, y):
            a, b = (x // size) % 2, (y // size) % 2
            if a and b:
                return tuple(max(0, c - 40) for c in alt)
            if a or b:
                return tuple((m + n) // 2 for m, n in zip(main, alt))
            return main
        return f
    if pattern == "polka dot":
        return lambda x, y: alt if ((x % 26) - 13) ** 2 + ((y % 26) - 13) ** 2 < 25 else main
    if pattern == "floral":
        return lambda x, y: alt if ((x + (y // 40) * 20) % 40 - 20) ** 2 + ((y % 40) - 20) ** 2 < 60 else main
    if pattern == "colour block":
        return lambda x, y: alt if y > 230 else main
    if pattern == "camo":
        return lambda x, y: alt if (x * 7 + y * 13 + (x * y) // 97) % 61 < 24 else main
    if pattern == "heathered":
        return lambda x, y: tuple(max(0, min(255, c + ((x * 31 + y * 17) % 9) - 4)) for c in main)
    return lambda x, y: main


def draw(shape, colour, pattern, alt, salt):
    main = COLOURS.get(colour, (120, 120, 120))
    alt_rgb = COLOURS.get(alt, (244, 244, 240) if sum(main) < 380 else (40, 44, 60))
    bg = (238, 234, 226)
    seed = zlib.crc32(salt.encode())
    bg = (bg[0] - seed % 7, bg[1] - (seed >> 3) % 7, bg[2] - (seed >> 6) % 7)
    dark = tuple(max(0, int(c * 0.55)) for c in main)
    light = tuple(min(255, int(c * 0.35 + 170)) for c in main)
    fill = paint_fn(pattern, main, alt_rgb)
    grid = [None] * (W * H)
    for kind, geo, paint in SHAPES[shape]():
        x0, y0, x1, y1 = (int(v) for v in bbox(kind, geo))
        for y in range(max(0, y0), min(H, y1)):
            row = y * W
            for x in range(max(0, x0), min(W, x1)):
                if inside(kind, geo, x + 0.5, y + 0.5):
                    grid[row + x] = None if paint == "bg" else paint
    out = bytearray(W * H * 3)
    outline = tuple(max(0, int(c * 0.35)) for c in main)
    for y in range(H):
        for x in range(W):
            i = y * W + x
            p = grid[i]
            if p is None:
                c = bg
            else:
                edge = x == 0 or y == 0 or x == W - 1 or y == H - 1 or grid[i - 1] is None or grid[i + 1] is None or grid[i - W] is None or grid[i + W] is None
                if edge:
                    c = outline
                elif p == "main":
                    c = fill(x, y)
                elif p == "alt":
                    c = alt_rgb
                elif p == "dark":
                    c = dark
                elif p == "light":
                    c = light
                else:
                    c = p
            out[i * 3:i * 3 + 3] = bytes(c)
    return png(W, H, out)


# ---------------------------------------------------------------------------------------------------------------
# Wardrobes

ALL = ["spring", "summer", "autumn", "winter"]
WARM = ["spring", "summer"]
MILD = ["spring", "summer", "autumn"]
COLD = ["autumn", "winter"]
COOL = ["spring", "autumn", "winter"]


def piece(key, category, name, brand, colour, pattern, formality, seasons, occasions, fabric, size, price, bought, shape, alt=None, fit="good", state="active", fit_notes=None):
    return dict(key=key, category=category, name=name, brand=brand, colour=colour, pattern=pattern, formality=formality, seasons=seasons,
                occasions=occasions, fabric=fabric, size=size, price=price, bought=bought, shape=shape, alt=alt, fit=fit, state=state, fitNotes=fit_notes)


ADAM = [
    piece("oxford-white", "shirt", "White oxford shirt", "J.Crew", "white", "solid", "smart casual", ALL, ["work", "date", "business"], "cotton oxford", "M", 79.50, "2024-09-14", "shirt"),
    piece("oxford-blue", "shirt", "Light blue oxford shirt", "J.Crew", "light blue", "solid", "smart casual", ALL, ["work", "date"], "cotton oxford", "M", 79.50, "2024-09-14", "shirt"),
    piece("stripe-shirt", "shirt", "Bengal stripe poplin shirt", "Charles Tyrwhitt", "blue", "striped", "business", ALL, ["work", "business"], "cotton poplin", "15.5/34", 89.00, "2025-01-20", "shirt", alt="white"),
    piece("flannel", "shirt", "Navy check flannel shirt", "Uniqlo", "navy", "check", "casual", COLD, ["casual", "errands", "outdoor"], "brushed cotton flannel", "M", 39.90, "2024-11-02", "shirt", alt="forest green"),
    piece("tee-white", "t-shirt", "Organic cotton crew tee", "Everlane", "white", "solid", "casual", ALL, ["casual", "errands", "work-from-home", "travel"], "organic cotton", "M", 30.00, "2025-04-10", "tee"),
    piece("tee-grey", "t-shirt", "Supima crew neck tee", "Uniqlo", "heather grey", "heathered", "casual", ALL, ["casual", "work-from-home"], "Supima cotton", "M", 19.90, "2025-04-10", "tee"),
    piece("polo-navy", "polo", "Pique polo", "J.Crew", "navy", "solid", "smart casual", WARM, ["casual", "date", "travel"], "cotton pique", "M", 59.50, "2025-05-18", "polo"),
    piece("breton", "long sleeve shirt", "Minquiers Breton top", "Saint James", "ecru", "breton stripe", "casual", COOL, ["casual", "date"], "heavy cotton jersey", "M", 115.00, "2023-10-08", "longsleeve", alt="navy"),
    piece("merino-crew", "sweater", "Merino crew jumper", "Quince", "navy", "solid", "smart casual", COLD, ["work", "date", "travel"], "extra-fine merino wool", "M", 49.90, "2024-10-21", "jumper"),
    piece("cashmere-crew", "sweater", "Mongolian cashmere crew", "Quince", "camel", "solid", "smart casual", COLD, ["dinner-party", "date", "winter-day"], "Mongolian cashmere", "M", 99.90, "2024-12-01", "jumper"),
    piece("hoodie", "hoodie", "Midweight pullover hoodie", "Reigning Champ", "heather grey", "heathered", "casual", COOL, ["casual", "work-from-home", "errands"], "cotton terry", "M", 140.00, "2024-02-11", "hoodie", alt="charcoal"),
    piece("suit", "suit", "Charcoal Lazio suit", "Suitsupply", "charcoal", "solid", "formal", ALL, ["business", "formal", "wedding"], "wool flannel", "40R", 599.00, "2023-03-30", "suit", alt="navy"),
    piece("suit-trousers", "suit trousers", "Charcoal Lazio suit trousers", "Suitsupply", "charcoal", "solid", "formal", ALL, ["business", "formal", "wedding"], "wool flannel", "32R", 0, "2023-03-30", "trousers"),
    piece("blazer", "blazer", "Ludlow unstructured blazer", "J.Crew", "navy", "solid", "business", COOL, ["work", "date", "dinner-party"], "Italian wool hopsack", "40R", 398.00, "2024-03-02", "blazer"),
    piece("denim-jacket", "jacket", "Trucker denim jacket", "Levi's", "denim blue", "solid", "casual", MILD, ["casual", "travel"], "cotton denim", "M", 98.00, "2022-04-16", "jacket"),
    piece("overcoat", "coat", "Wool topcoat", "Everlane", "camel", "solid", "business", ["winter"], ["work", "business", "winter-day"], "recycled wool blend", "M", 298.00, "2023-11-25", "coat"),
    piece("parka", "parka", "Tres 3-in-1 down parka", "Patagonia", "navy", "solid", "casual", ["winter"], ["winter-day", "outdoor", "travel", "ski"], "recycled nylon, down fill", "M", 699.00, "2022-12-10", "parka"),
    piece("rain-shell", "rain jacket", "Beta Gore-Tex rain shell", "Arc'teryx", "teal", "solid", "athletic", ALL, ["hiking", "outdoor", "travel", "running"], "Gore-Tex ePE, waterproof", "M", 400.00, "2024-08-19", "rain"),
    piece("jeans-dark", "jeans", "511 slim jeans, rinse", "Levi's", "indigo", "solid", "casual", ALL, ["casual", "date", "travel"], "selvedge denim", "32x32", 98.00, "2024-01-05", "jeans"),
    piece("chinos-khaki", "chinos", "484 slim stretch chinos", "J.Crew", "khaki", "solid", "smart casual", ALL, ["work", "casual", "date"], "stretch cotton twill", "32x32", 79.50, "2024-05-09", "chinos"),
    piece("trousers-grey", "trousers", "Grey wool trousers", "Suitsupply", "grey", "solid", "business", COOL, ["work", "business", "dinner-party"], "wool", "32R", 169.00, "2024-02-20", "trousers"),
    piece("shorts", "shorts", "Baggies shorts 5in", "Patagonia", "khaki", "solid", "casual", ["summer"], ["casual", "swim", "travel"], "recycled nylon", "M", 59.00, "2025-06-01", "shorts"),
    piece("sweatpants", "sweatpants", "City Sweat joggers", "Lululemon", "charcoal", "heathered", "casual", COOL, ["work-from-home", "errands", "travel"], "French terry", "M", 118.00, "2024-12-26", "sweatpants"),
    piece("run-top", "running shirt", "Dri-FIT Miler running top", "Nike", "orange", "solid", "athletic", MILD, ["running", "gym", "tennis"], "recycled polyester, wicking", "M", 35.00, "2025-02-14", "tee"),
    piece("run-shorts", "running shorts", "Pace Breaker lined shorts 7in", "Lululemon", "black", "solid", "athletic", MILD, ["running", "gym", "tennis"], "Swift Ultra fabric", "M", 68.00, "2025-02-14", "shorts"),
    piece("run-tights", "running tights", "Surge running tights", "Lululemon", "black", "solid", "athletic", COLD, ["running", "ski", "hiking"], "brushed Nulux", "M", 118.00, "2024-11-18", "leggings"),
    piece("run-jacket", "running jacket", "Windrunner running jacket", "Nike", "red", "colour block", "athletic", COOL, ["running", "cycling"], "ripstop nylon, wind-resistant", "M", 110.00, "2024-10-30", "rain", alt="black"),
    piece("base-layer", "long sleeve shirt", "Merino 250 base layer crew", "Smartwool", "charcoal", "solid", "athletic", COLD, ["ski", "hiking", "running", "climbing"], "merino wool thermal", "M", 115.00, "2023-12-15", "longsleeve"),
    piece("fleece", "fleece", "R1 Air fleece zip neck", "Patagonia", "forest green", "solid", "athletic", COLD, ["hiking", "ski", "climbing", "outdoor"], "recycled polyester fleece", "M", 149.00, "2024-09-28", "jumper"),
    piece("ski-jacket", "jacket", "Sabre insulated ski jacket", "Arc'teryx", "yellow", "solid", "athletic", ["winter"], ["ski"], "Gore-Tex, insulated", "M", 800.00, "2023-01-07", "parka"),
    piece("swim-trunks", "swimwear", "Hydro swim trunks", "Vilebrequin", "sky blue", "polka dot", "casual", ["summer"], ["swim", "casual"], "quick-dry nylon", "M", 240.00, "2024-07-01", "trunks", alt="white"),
    piece("tie-navy", "tie", "Navy silk grenadine tie", "Drake's", "navy", "solid", "formal", ALL, ["business", "formal", "wedding"], "silk grenadine", "OS", 195.00, "2023-03-30", "tie"),
    piece("tie-burgundy", "tie", "Burgundy knit tie", "J.Crew", "burgundy", "solid", "business", COOL, ["work", "business"], "silk knit", "OS", 69.50, "2024-03-02", "tie"),
    piece("belt-brown", "belt", "Brown leather dress belt", "Allen Edmonds", "brown", "solid", "business", ALL, ["work", "business", "formal"], "full-grain leather", "34", 95.00, "2023-03-30", "belt"),
    piece("watch-steel", "watch", "Presage automatic watch", "Seiko", "silver", "solid", "business", ALL, ["work", "business", "formal", "date"], "stainless steel", "OS", 425.00, "2022-06-18", "watch", alt="navy"),
    piece("watch-sport", "watch", "Forerunner 265 sports watch", "Garmin", "black", "solid", "athletic", ALL, ["running", "cycling", "hiking", "swim"], "fibre-reinforced polymer", "OS", 449.99, "2024-04-02", "watch"),
    piece("sunglasses", "sunglasses", "Wayfarer sunglasses", "Ray-Ban", "black", "solid", "casual", WARM, ["casual", "travel", "outdoor"], "acetate", "OS", 171.00, "2023-05-27", "sunglasses"),
    piece("cap", "cap", "P-6 trucker cap", "Patagonia", "navy", "solid", "casual", MILD, ["casual", "hiking", "running"], "organic cotton canvas", "OS", 39.00, "2024-06-30", "cap"),
    piece("beanie", "beanie", "Bird Head toque", "Arc'teryx", "black", "solid", "casual", ["winter"], ["ski", "winter-day", "running"], "wool blend", "OS", 40.00, "2023-11-30", "beanie"),
    piece("scarf", "scarf", "Cashmere scarf", "Johnstons of Elgin", "grey", "tartan", "smart casual", ["winter"], ["work", "winter-day"], "cashmere", "OS", 175.00, "2023-12-18", "scarf", alt="navy"),
    piece("gloves", "gloves", "Leather ski gloves", "Hestra", "black", "solid", "casual", ["winter"], ["ski", "winter-day"], "goat leather, insulated", "9", 130.00, "2023-01-07", "gloves"),
    piece("socks", "socks", "Merino ankle socks", "Bombas", "grey", "striped", "casual", ALL, ["casual", "running", "hiking"], "merino wool", "L", 18.00, "2025-01-03", "socks", alt="navy"),
    piece("sneakers", "sneakers", "Achilles low sneakers", "Common Projects", "white", "solid", "smart casual", MILD, ["casual", "date", "travel"], "leather", "10", 425.00, "2023-04-12", "sneakers"),
    piece("runners", "running shoes", "Clifton 9 running shoes", "Hoka", "blue", "colour block", "athletic", ALL, ["running", "gym"], "engineered mesh", "10", 145.00, "2025-01-11", "runners", alt="yellow"),
    piece("hiking-boots", "hiking boots", "X Ultra 4 Mid GTX hiking boots", "Salomon", "brown", "solid", "athletic", ALL, ["hiking", "outdoor", "climbing"], "suede, Gore-Tex", "10", 175.00, "2024-08-19", "hikers", alt="orange"),
    piece("boots", "boots", "Iron Ranger boots", "Red Wing", "brown", "solid", "smart casual", COLD, ["casual", "date", "winter-day"], "Amber Harness leather", "10", 369.00, "2021-10-02", "boots"),
    piece("dress-shoes", "shoes", "Park Avenue oxfords", "Allen Edmonds", "black", "solid", "formal", ALL, ["business", "formal", "wedding"], "calfskin", "10", 425.00, "2023-03-30", "oxfords"),
    piece("sandals", "sandals", "Arizona sandals", "Birkenstock", "tan", "solid", "casual", ["summer"], ["swim", "casual"], "oiled leather", "43", 145.00, "2024-06-08", "sandals"),
    # Drafts left in Review.
    piece("linen-shirt", "shirt", "Linen camp collar shirt", "Quince", "sage", "solid", "casual", ["summer"], ["casual", "travel"], "European linen", "M", 39.90, "2025-06-20", "shirt", state="draft"),
    piece("which-shirt", "shirt", "Gingham shirt", None, "light blue", "gingham", "smart casual", WARM, ["work"], "cotton", "M", 59.00, "2025-05-30", "shirt", alt="white", state="which"),
]

MUM = [
    piece("silk-blouse", "blouse", "Washable silk blouse", "Quince", "cream", "solid", "smart casual", ALL, ["work", "date", "dinner-party"], "washable silk", "S", 59.90, "2024-09-02", "shirt"),
    piece("breton", "long sleeve shirt", "Breton stripe top", "Boden", "white", "breton stripe", "casual", COOL, ["casual", "travel"], "cotton jersey", "S", 45.00, "2024-03-11", "longsleeve", alt="navy"),
    piece("tee-white", "t-shirt", "Organic cotton box-cut tee", "Everlane", "white", "solid", "casual", ALL, ["casual", "errands", "swim"], "organic cotton", "S", 30.00, "2025-04-12", "tee"),
    piece("tee-black", "t-shirt", "Supima crew tee", "Uniqlo", "black", "solid", "casual", ALL, ["casual", "work-from-home"], "Supima cotton", "S", 14.90, "2025-04-12", "tee"),
    piece("polo-pink", "polo", "Pique polo", "Lacoste", "pink", "solid", "smart casual", WARM, ["casual", "tennis"], "cotton pique", "S", 90.00, "2024-06-14", "polo"),
    piece("cardigan", "cardigan", "Jackie cardigan", "J.Crew", "camel", "solid", "smart casual", COOL, ["work", "casual", "travel"], "cotton blend", "S", 89.50, "2023-10-19", "cardigan"),
    piece("cashmere", "sweater", "Cashmere crew jumper", "Quince", "lavender", "solid", "smart casual", COLD, ["casual", "date", "winter-day"], "Mongolian cashmere", "S", 59.90, "2024-11-29", "jumper"),
    piece("hoodie", "hoodie", "Scuba oversized half-zip hoodie", "Lululemon", "sage", "solid", "casual", COOL, ["casual", "work-from-home", "running"], "cotton fleece", "S", 118.00, "2025-01-02", "hoodie"),
    piece("trench", "coat", "Classic trench coat", "& Other Stories", "beige", "solid", "smart casual", ["spring", "autumn"], ["work", "travel", "date"], "cotton gabardine", "S", 179.00, "2024-03-28", "coat"),
    piece("wool-coat", "coat", "Double-faced wool coat", "COS", "charcoal", "solid", "business", ["winter"], ["work", "winter-day", "dinner-party"], "wool cashmere", "S", 290.00, "2023-11-11", "coat"),
    piece("puffer", "jacket", "Down sweater jacket", "Patagonia", "forest green", "solid", "casual", ["winter"], ["outdoor", "winter-day", "hiking", "travel"], "recycled down", "S", 279.00, "2023-12-02", "parka"),
    piece("denim-jacket", "jacket", "Oversized denim jacket", "Madewell", "denim blue", "solid", "casual", MILD, ["casual", "errands"], "cotton denim", "S", 138.00, "2024-04-20", "jacket"),
    piece("jeans", "jeans", "Perfect vintage jeans", "Madewell", "indigo", "solid", "casual", ALL, ["casual", "date", "travel"], "rigid denim", "27", 128.00, "2024-02-14", "jeans"),
    piece("jeans-white", "jeans", "White straight jeans", "Everlane", "white", "solid", "casual", WARM, ["casual", "date"], "organic cotton denim", "27", 98.00, "2025-05-01", "jeans"),
    piece("trousers", "trousers", "Wide-leg trousers", "Theory", "black", "solid", "business", ALL, ["work", "business", "dinner-party"], "crepe", "4", 295.00, "2023-09-08", "trousers"),
    piece("shorts", "shorts", "Linen pull-on shorts", "J.Crew", "stone", "solid", "casual", ["summer"], ["casual", "swim"], "linen", "S", 59.50, "2025-06-05", "shorts"),
    piece("sweatpants", "sweatpants", "Softstreme joggers", "Lululemon", "heather grey", "heathered", "casual", COOL, ["work-from-home", "errands", "travel"], "Softstreme", "4", 118.00, "2024-12-26", "sweatpants"),
    piece("skirt-midi", "skirt", "Pleated midi skirt", "COS", "rust", "solid", "smart casual", COOL, ["work", "dinner-party", "date"], "recycled polyester", "S", 115.00, "2024-10-10", "skirt"),
    piece("skirt-denim", "skirt", "Denim mini skirt", "Madewell", "denim blue", "solid", "casual", WARM, ["casual", "errands"], "cotton denim", "S", 78.00, "2025-04-26", "skirt"),
    piece("dress-wrap", "dress", "Polka dot wrap dress", "Reformation", "navy", "polka dot", "smart casual", WARM, ["date", "dinner-party", "wedding"], "viscose", "S", 248.00, "2024-05-25", "dress", alt="white"),
    piece("dress-linen", "dress", "Linen midi dress", "Quince", "sky blue", "solid", "casual", ["summer"], ["casual", "swim", "travel"], "European linen", "S", 69.90, "2025-06-02", "dress"),
    piece("dress-black", "dress", "Floral slip dress", "Reformation", "black", "floral", "formal", ALL, ["formal", "wedding", "dinner-party"], "silk", "S", 278.00, "2023-08-12", "dress", alt="blush"),
    piece("swimsuit", "swimsuit", "Scoop one-piece swimsuit", "Summersalt", "coral", "solid", "casual", ["summer"], ["swim"], "recycled nylon", "S", 95.00, "2025-05-20", "swimsuit"),
    piece("leggings", "leggings", "Align high-rise leggings", "Lululemon", "black", "solid", "athletic", ALL, ["running", "yoga", "climbing", "gym"], "Nulu", "4", 98.00, "2024-01-08", "leggings"),
    piece("run-top", "running shirt", "Swiftly Tech short sleeve", "Lululemon", "blue", "heathered", "athletic", MILD, ["running", "tennis", "gym"], "seamless wicking knit", "4", 78.00, "2025-02-09", "tee"),
    piece("tennis-skirt", "skirt", "Court skirt", "Lululemon", "white", "solid", "athletic", WARM, ["tennis"], "Swift Ultra fabric", "4", 78.00, "2025-05-12", "skirt"),
    piece("run-jacket", "running jacket", "Fast and Free running jacket", "Lululemon", "coral", "solid", "athletic", COOL, ["running", "hiking"], "water-repellent nylon", "4", 148.00, "2024-10-06", "rain"),
    piece("ski-jacket", "jacket", "Alphelia ski jacket", "Helly Hansen", "white", "solid", "athletic", ["winter"], ["ski"], "insulated Helly Tech", "S", 450.00, "2023-01-15", "parka"),
    piece("ski-pants", "trousers", "Legendary insulated ski trousers", "Helly Hansen", "black", "solid", "athletic", ["winter"], ["ski"], "insulated Helly Tech", "S", 200.00, "2023-01-15", "trousers"),
    piece("necklace-gold", "necklace", "Bold chain necklace", "Mejuri", "gold", "solid", "smart casual", ALL, ["date", "dinner-party", "work"], "14k gold vermeil", "OS", 148.00, "2024-12-20", "necklace"),
    piece("necklace-pearl", "necklace", "Pearl pendant necklace", "Mejuri", "white", "solid", "formal", ALL, ["wedding", "formal"], "freshwater pearl, gold", "OS", 98.00, "2023-12-20", "necklace"),
    piece("bracelet", "bracelet", "Gold beaded bracelet", "Mejuri", "gold", "solid", "smart casual", ALL, ["date", "dinner-party", "casual"], "14k gold vermeil", "OS", 78.00, "2024-12-20", "bracelet", alt="white"),
    piece("bracelet-bangle", "bracelet", "Silver bangle", "Monica Vinader", "silver", "solid", "smart casual", ALL, ["work", "casual"], "sterling silver", "OS", 120.00, "2022-09-03", "bracelet"),
    piece("hoops", "earrings", "Gold hoop earrings", "Mejuri", "gold", "solid", "smart casual", ALL, ["work", "date", "dinner-party", "casual"], "14k gold vermeil", "OS", 68.00, "2023-06-11", "earrings"),
    piece("pearl-studs", "earrings", "Pearl drop earrings", "Mejuri", "white", "solid", "formal", ALL, ["wedding", "formal"], "freshwater pearl", "OS", 88.00, "2023-06-11", "earrings", alt="gold"),
    piece("silk-scarf", "scarf", "Printed silk scarf", "Liberty", "teal", "floral", "smart casual", COOL, ["work", "travel"], "silk twill", "OS", 125.00, "2024-04-01", "scarf", alt="mustard"),
    piece("sun-hat", "hat", "Packable straw sun hat", "Janessa Leone", "beige", "solid", "casual", ["summer"], ["swim", "travel"], "straw", "M", 160.00, "2024-06-21", "hat"),
    piece("sunglasses", "sunglasses", "Cat-eye sunglasses", "Le Specs", "tortoiseshell", "solid", "casual", WARM, ["casual", "swim", "travel"], "acetate", "OS", 79.00, "2024-06-21", "sunglasses"),
    piece("watch", "watch", "Weekender watch", "Timex", "tan", "solid", "casual", ALL, ["casual", "work", "travel"], "leather strap", "OS", 65.00, "2021-11-26", "watch", alt="white"),
    piece("belt", "belt", "Skinny leather belt", "Madewell", "tan", "solid", "casual", ALL, ["casual", "work"], "leather", "S", 48.00, "2024-02-14", "belt"),
    piece("gloves", "gloves", "Leather gloves", "Hestra", "brown", "solid", "smart casual", ["winter"], ["winter-day", "work"], "lambskin", "7", 110.00, "2023-12-02", "gloves"),
    piece("socks", "socks", "Cotton ankle socks", "Bombas", "white", "solid", "casual", ALL, ["casual", "running", "tennis"], "cotton", "M", 13.00, "2025-01-05", "socks"),
    piece("sneakers", "sneakers", "V-10 leather sneakers", "Veja", "white", "solid", "casual", MILD, ["casual", "travel", "tennis"], "leather", "38", 175.00, "2024-03-30", "sneakers"),
    piece("runners", "running shoes", "Ghost 16 running shoes", "Brooks", "pink", "colour block", "athletic", ALL, ["running", "gym"], "engineered mesh", "38", 140.00, "2025-02-01", "runners", alt="purple"),
    piece("ankle-boots", "boots", "Chelsea boots", "Blundstone", "brown", "solid", "casual", COLD, ["casual", "errands", "winter-day", "hiking"], "oiled leather", "38", 230.00, "2023-10-02", "boots"),
    piece("heels", "heels", "Pointed slingback heels", "Sam Edelman", "black", "solid", "formal", ALL, ["formal", "wedding", "dinner-party"], "leather", "38", 140.00, "2024-05-25", "heels"),
    piece("sandals", "sandals", "Leather slide sandals", "Ancient Greek Sandals", "tan", "solid", "casual", ["summer"], ["swim", "casual", "travel"], "leather", "38", 215.00, "2024-06-21", "sandals"),
    piece("bag", "bag", "Woven tote", "Madewell", "camel", "solid", "casual", ["summer"], ["swim", "travel"], "woven leather", "OS", 168.00, "2024-06-21", "bag"),
    piece("draft-skirt", "skirt", "Gingham midi skirt", "Boden", "green", "gingham", "casual", WARM, ["casual"], "cotton", "S", 95.00, "2025-06-18", "skirt", alt="white", state="draft"),
]

DAD = [
    piece("oxford-white", "shirt", "Non-iron oxford shirt", "Brooks Brothers", "white", "solid", "business", ALL, ["work", "business"], "Supima cotton oxford", "16/35", 98.00, "2024-01-15", "shirt"),
    piece("oxford-pink", "shirt", "Pink oxford shirt", "Brooks Brothers", "pink", "solid", "smart casual", ALL, ["work", "dinner-party"], "Supima cotton oxford", "16/35", 98.00, "2024-01-15", "shirt"),
    piece("check-shirt", "shirt", "Tattersall check shirt", "Charles Tyrwhitt", "cream", "check", "smart casual", COOL, ["casual", "dinner-party"], "brushed cotton", "16/35", 79.00, "2023-10-30", "shirt", alt="burgundy"),
    piece("flannel", "shirt", "Plaid flannel shirt", "L.L.Bean", "red", "plaid", "casual", COLD, ["casual", "outdoor", "errands"], "cotton flannel", "L", 59.95, "2022-11-24", "shirt", alt="black"),
    piece("tee-navy", "t-shirt", "Pocket tee", "L.L.Bean", "navy", "solid", "casual", ALL, ["casual", "errands"], "cotton", "L", 24.95, "2025-03-20", "tee"),
    piece("tee-grey", "t-shirt", "Supima crew neck tee", "Uniqlo", "grey", "solid", "casual", ALL, ["casual", "work-from-home"], "Supima cotton", "L", 19.90, "2025-03-20", "tee"),
    piece("polo-green", "polo", "Classic fit polo", "Polo Ralph Lauren", "forest green", "solid", "smart casual", WARM, ["casual", "dinner-party", "travel"], "cotton mesh", "L", 98.00, "2024-05-30", "polo"),
    piece("polo-stripe", "polo", "Striped pique polo", "J.Crew", "sky blue", "striped", "casual", ["summer"], ["casual"], "cotton pique", "L", 59.50, "2025-05-30", "polo", alt="white"),
    piece("henley", "long sleeve shirt", "Waffle henley", "L.L.Bean", "olive", "solid", "casual", COLD, ["casual", "outdoor"], "cotton waffle knit", "L", 49.95, "2023-11-05", "longsleeve"),
    piece("quarter-zip", "sweater", "Merino quarter-zip jumper", "Peter Millar", "navy", "solid", "smart casual", COOL, ["work", "travel", "casual"], "merino wool", "L", 165.00, "2023-12-24", "jumper"),
    piece("cardigan", "cardigan", "Shawl collar cardigan", "J.Crew", "charcoal", "heathered", "smart casual", COLD, ["casual", "winter-day"], "lambswool", "L", 128.00, "2022-12-24", "cardigan"),
    piece("sweatshirt", "hoodie", "Original Heavyweight hoodie", "Champion", "navy", "solid", "casual", COOL, ["casual", "work-from-home"], "cotton fleece", "L", 60.00, "2024-02-02", "hoodie"),
    piece("suit", "suit", "Navy Regent suit", "Brooks Brothers", "navy", "pinstripe", "formal", ALL, ["business", "formal", "wedding"], "worsted wool", "42R", 998.00, "2021-09-18", "suit", alt="burgundy"),
    piece("suit-trousers", "suit trousers", "Navy Regent suit trousers", "Brooks Brothers", "navy", "pinstripe", "formal", ALL, ["business", "formal", "wedding"], "worsted wool", "36R", 0, "2021-09-18", "trousers", alt="light grey"),
    piece("wax-jacket", "jacket", "Bedale waxed jacket", "Barbour", "olive", "solid", "casual", COOL, ["outdoor", "casual", "travel"], "waxed cotton", "L", 495.00, "2019-10-12", "jacket"),
    piece("overcoat", "coat", "Herringbone overcoat", "J.Crew", "charcoal", "solid", "business", ["winter"], ["work", "business", "winter-day"], "Italian wool", "L", 425.00, "2021-11-26", "coat"),
    piece("rain", "rain jacket", "Torrentshell 3L rain jacket", "Patagonia", "red", "solid", "athletic", ALL, ["hiking", "outdoor", "cycling"], "recycled nylon, waterproof", "L", 179.00, "2023-04-01", "rain"),
    piece("chinos-stone", "chinos", "Classic chinos", "Bonobos", "stone", "solid", "smart casual", ALL, ["work", "casual", "dinner-party"], "cotton twill", "36x32", 99.00, "2024-04-11", "chinos"),
    piece("chinos-olive", "chinos", "Washed chinos", "L.L.Bean", "olive", "solid", "casual", ALL, ["casual", "outdoor"], "cotton twill", "36x32", 59.95, "2023-04-11", "chinos"),
    piece("cords", "trousers", "Corduroy trousers", "Peter Millar", "brown", "solid", "smart casual", COLD, ["casual", "dinner-party"], "cotton corduroy", "36R", 145.00, "2022-10-15", "trousers"),
    piece("jeans", "jeans", "501 original jeans", "Levi's", "denim blue", "solid", "casual", ALL, ["casual", "errands"], "cotton denim", "36x32", 79.50, "2023-06-01", "jeans"),
    piece("shorts", "shorts", "Stretch chino shorts", "J.Crew", "navy", "solid", "casual", ["summer"], ["casual", "tennis"], "stretch cotton", "36", 59.50, "2025-05-30", "shorts"),
    piece("sweatpants", "sweatpants", "Reverse Weave joggers", "Champion", "grey", "heathered", "casual", COOL, ["work-from-home", "errands"], "cotton fleece", "L", 65.00, "2024-02-02", "sweatpants"),
    piece("bike-jersey", "bike jersey", "Core cycling jersey", "Rapha", "navy", "colour block", "athletic", MILD, ["cycling"], "recycled polyester, wicking", "L", 95.00, "2024-04-27", "jersey", alt="pink"),
    piece("bib-shorts", "bib shorts", "Core cargo bib shorts", "Rapha", "black", "solid", "athletic", MILD, ["cycling"], "Lycra, chamois pad", "L", 185.00, "2024-04-27", "bib"),
    piece("cycling-gloves", "gloves", "Pro Team mitts", "Rapha", "black", "solid", "athletic", WARM, ["cycling"], "mesh and synthetic leather", "L", 60.00, "2024-04-27", "gloves"),
    piece("tennis-top", "athletic top", "Court Dri-FIT tennis top", "Nike", "white", "solid", "athletic", WARM, ["tennis", "running", "gym"], "recycled polyester, wicking", "L", 40.00, "2024-06-08", "tee"),
    piece("swim", "swimwear", "Swim trunks", "Orlebar Brown", "navy", "solid", "casual", ["summer"], ["swim"], "quick-dry polyester", "L", 245.00, "2023-07-15", "trunks"),
    piece("tie-repp", "tie", "Repp stripe tie", "Brooks Brothers", "navy", "striped", "business", ALL, ["business", "work", "formal"], "silk repp", "OS", 89.50, "2021-09-18", "tie", alt="red"),
    piece("tie-paisley", "tie", "Paisley silk tie", "Liberty", "burgundy", "polka dot", "formal", ALL, ["wedding", "formal"], "silk", "OS", 95.00, "2022-06-10", "tie", alt="gold"),
    piece("belt", "belt", "Dark brown leather belt", "Allen Edmonds", "dark brown", "solid", "business", ALL, ["work", "business", "formal", "casual"], "full-grain leather", "38", 95.00, "2021-09-18", "belt"),
    piece("watch", "watch", "Seamaster diver watch", "Omega", "silver", "solid", "business", ALL, ["work", "business", "formal", "dinner-party"], "stainless steel", "OS", 5600.00, "2015-03-14", "watch", alt="blue"),
    piece("flat-cap", "hat", "Wool flat cap", "Barbour", "brown", "tartan", "casual", COLD, ["outdoor", "casual"], "wool tweed", "M", 55.00, "2020-12-24", "cap", alt="olive"),
    piece("sunglasses", "sunglasses", "Aviator sunglasses", "Ray-Ban", "gold", "solid", "casual", WARM, ["casual", "cycling", "travel"], "metal", "OS", 171.00, "2022-06-10", "sunglasses"),
    piece("scarf", "scarf", "Lambswool scarf", "Johnstons of Elgin", "burgundy", "tartan", "casual", ["winter"], ["winter-day", "work"], "lambswool", "OS", 95.00, "2022-12-24", "scarf", alt="navy"),
    piece("gloves", "gloves", "Leather driving gloves", "Dents", "brown", "solid", "smart casual", ["winter"], ["winter-day", "work"], "deerskin", "L", 85.00, "2021-12-24", "gloves"),
    piece("socks", "socks", "Argyle wool socks", "Pantherella", "navy", "check", "smart casual", COLD, ["work", "business"], "merino wool", "L", 28.00, "2024-12-24", "socks", alt="burgundy"),
    piece("sneakers", "sneakers", "990v6 sneakers", "New Balance", "grey", "solid", "casual", ALL, ["casual", "errands", "travel"], "suede and mesh", "11", 199.99, "2024-09-07", "sneakers"),
    piece("hiking-boots", "hiking boots", "Moab 3 Mid hiking boots", "Merrell", "brown", "solid", "athletic", ALL, ["hiking", "outdoor"], "suede, waterproof", "11", 145.00, "2023-04-01", "hikers", alt="olive"),
    piece("loafers", "loafers", "Penny loafers", "G.H. Bass", "burgundy", "solid", "smart casual", ALL, ["work", "dinner-party", "date"], "leather", "11", 185.00, "2022-05-19", "loafers"),
    piece("dress-shoes", "shoes", "Strand cap-toe oxfords", "Allen Edmonds", "brown", "solid", "formal", ALL, ["business", "formal", "wedding"], "calfskin", "11", 425.00, "2021-09-18", "oxfords"),
    piece("sandals", "sandals", "Hiking sandals", "Teva", "black", "solid", "casual", ["summer"], ["swim", "hiking", "casual"], "recycled polyester webbing", "11", 60.00, "2024-06-30", "sandals"),
    piece("draft-sweater", "sweater", "Aran fisherman jumper", "Inis Meain", "cream", "solid", "casual", COLD, ["casual", "winter-day"], "merino wool", "L", 520.00, "2025-06-15", "jumper", state="draft"),
]

# Outfits: (key, name, occasion, favourite, garment keys)
OUTFITS = {
    "adam": [
        ("work", "Office Tuesday", "work", True, ["oxford-blue", "chinos-khaki", "merino-crew", "belt-brown", "watch-steel", "boots"]),
        ("casual", "Weekend coffee", "casual", False, ["tee-white", "jeans-dark", "denim-jacket", "sneakers", "sunglasses"]),
        ("dinner", "Dinner in the West Loop", "date", True, ["oxford-white", "blazer", "jeans-dark", "belt-brown", "watch-steel", "sneakers"]),
        ("suit", "Charcoal suit, navy tie", "business", True, ["oxford-white", "suit", "suit-trousers", "tie-navy", "belt-brown", "watch-steel", "dress-shoes"]),
        ("running-cold", "Cold morning run", "running", False, ["base-layer", "run-jacket", "run-tights", "runners", "beanie", "watch-sport"]),
        ("running", "Easy summer run", "running", False, ["run-top", "run-shorts", "runners", "cap", "watch-sport", "socks"]),
        ("winter", "Commute in the snow", "winter-day", False, ["cashmere-crew", "trousers-grey", "overcoat", "scarf", "gloves", "boots"]),
        ("accessories", "Gallery opening", "dinner-party", False, ["stripe-shirt", "blazer", "chinos-khaki", "tie-burgundy", "belt-brown", "watch-steel", "sunglasses", "sneakers"]),
        ("hike", "Day hike", "hiking", False, ["tee-grey", "fleece", "rain-shell", "shorts", "hiking-boots", "cap"]),
        ("wfh", "Working from home", "work-from-home", False, ["tee-grey", "hoodie", "sweatpants", "sneakers"]),
        ("beach", "Beach day", "swim", False, ["polo-navy", "swim-trunks", "sandals", "sunglasses"]),
    ],
    "mum": [
        ("work", "Client meeting", "work", True, ["silk-blouse", "trousers", "trench", "belt", "hoops", "necklace-gold", "heels"]),
        ("casual", "Saturday market", "casual", False, ["breton", "jeans", "denim-jacket", "sneakers", "sunglasses"]),
        ("dinner", "Dinner with Dad", "dinner-party", True, ["dress-wrap", "cardigan", "necklace-gold", "bracelet", "hoops", "heels"]),
        ("wedding", "Summer wedding", "wedding", True, ["dress-black", "necklace-pearl", "pearl-studs", "bracelet", "heels"]),
        ("jewellery", "Gold on gold", "date", False, ["silk-blouse", "skirt-midi", "necklace-gold", "bracelet", "bracelet-bangle", "hoops", "watch", "ankle-boots"]),
        ("running", "Riverside run", "running", False, ["run-top", "leggings", "run-jacket", "runners", "socks"]),
        ("tennis", "Doubles at the club", "tennis", False, ["polo-pink", "tennis-skirt", "sneakers", "socks"]),
        ("beach", "Beach day", "swim", True, ["swimsuit", "dress-linen", "sun-hat", "sunglasses", "sandals"]),
        ("winter", "Winter walk", "winter-day", False, ["cashmere", "jeans", "wool-coat", "gloves", "ankle-boots"]),
        ("ski", "First day on the slopes", "ski", False, ["ski-jacket", "ski-pants", "hoodie", "gloves", "ankle-boots"]),
    ],
    "dad": [
        ("work", "Board meeting", "work", True, ["oxford-white", "quarter-zip", "chinos-stone", "belt", "watch", "loafers"]),
        ("suit", "Navy suit for the wedding", "wedding", True, ["oxford-white", "suit", "suit-trousers", "tie-paisley", "belt", "watch", "dress-shoes"]),
        ("business", "Pinstripe and repp tie", "business", False, ["oxford-pink", "suit", "suit-trousers", "tie-repp", "belt", "watch", "socks", "dress-shoes"]),
        ("casual", "Garden centre run", "casual", False, ["tee-navy", "chinos-olive", "wax-jacket", "sneakers", "flat-cap"]),
        ("dinner", "Sunday lunch", "dinner-party", False, ["check-shirt", "cords", "cardigan", "belt", "watch", "loafers"]),
        ("cycling", "Sunday club ride", "cycling", True, ["bike-jersey", "bib-shorts", "cycling-gloves", "sunglasses", "sneakers"]),
        ("tennis", "Tennis with Mum", "tennis", False, ["tennis-top", "shorts", "sneakers", "socks"]),
        ("hike", "Fell walk", "hiking", False, ["henley", "rain", "chinos-olive", "hiking-boots", "flat-cap"]),
        ("winter", "Cold commute", "winter-day", False, ["oxford-white", "quarter-zip", "chinos-stone", "overcoat", "scarf", "gloves", "loafers"]),
        ("beach", "Beach day", "swim", False, ["polo-stripe", "swim", "sandals", "sunglasses"]),
    ],
}

SIZES = {
    "adam": [("shirt", "J.Crew", "M", "good", "Slim fit is right; classic is boxy"), ("jeans", "Levi's", "32x32", "good", "511 slim"),
             ("sneakers", "Common Projects", "10", "small", "Size up to 43 EU"), ("suit", "Suitsupply", "40R", "good", "Lazio fit"),
             ("running shoes", "Hoka", "10", "good", None), ("t-shirt", "Uniqlo", "M", "large", "Runs big after washing")],
    "mum": [("dress", "Reformation", "S", "good", None), ("jeans", "Madewell", "27", "good", "Petite length is too short"),
            ("leggings", "Lululemon", "4", "good", "25in inseam"), ("sweater", "Quince", "S", "large", "Size down for a closer fit"),
            ("sneakers", "Veja", "38", "good", None)],
    "dad": [("shirt", "Brooks Brothers", "16/35", "good", "Regent fit"), ("chinos", "Bonobos", "36x32", "small", "Size up in the athletic fit"),
            ("bike jersey", "Rapha", "L", "good", "Core is a relaxed cut"), ("suit", "Brooks Brothers", "42R", "good", None),
            ("hiking boots", "Merrell", "11", "good", "Wide fit")],
}

PROFILES = {
    "adam": {"likedColors": ["navy", "white", "olive", "camel", "charcoal"], "avoidedColors": ["orange", "lavender"],
             "measurements": [{"name": "chest", "value": "40 in"}, {"name": "waist", "value": "32 in"}, {"name": "inseam", "value": "32 in"}, {"name": "neck", "value": "15.5 in"}, {"name": "shoe size", "value": "US 10"}]},
    "mum": {"likedColors": ["cream", "navy", "coral", "sage", "gold"], "avoidedColors": ["mustard", "neon"],
            "measurements": [{"name": "chest", "value": "34 in"}, {"name": "waist", "value": "27 in"}, {"name": "hips", "value": "37 in"}, {"name": "shoe size", "value": "EU 38"}]},
    "dad": {"likedColors": ["navy", "burgundy", "olive", "brown"], "avoidedColors": ["pink", "yellow"],
            "measurements": [{"name": "chest", "value": "42 in"}, {"name": "waist", "value": "36 in"}, {"name": "inseam", "value": "32 in"}, {"name": "neck", "value": "16 in"}, {"name": "shoe size", "value": "US 11"}]},
}

PACKING_LISTS = {
    "Beach weekend": [("Swimsuit", 2, "swimming or beach"), ("Sandals", 1, "swimming or beach"), ("Sun hat", 1, None), ("Sunglasses", 1, None),
                      ("Sunscreen", 1, None), ("Beach towel", 1, "swimming or beach"), ("Linen cover-up", 1, None), ("Tees", 3, None), ("Running kit", 1, "running")],
    "Ski trip": [("Ski jacket", 1, "skiing"), ("Ski trousers", 1, "skiing"), ("Base layers", 3, "skiing"), ("Ski socks", 4, "skiing"), ("Ski gloves", 1, "skiing"),
                 ("Beanie", 1, None), ("Goggles", 1, "skiing"), ("Fleece", 1, None), ("Snow boots", 1, None), ("Swimsuit for the hot tub", 1, "swimming or beach")],
    "Work travel": [("Laptop and charger", 1, None), ("Dress shirts", 3, "business meetings"), ("Blazer", 1, "business meetings"), ("Dress shoes", 1, "business meetings"),
                    ("Ties", 2, "business meetings"), ("Socks", 4, None), ("Running kit", 1, "running"), ("Running shoes", 1, "running"), ("Toiletries", 1, None), ("Phone charger", 1, None)],
}


TRIPS = {
    "adam": [
        dict(key="chicago", name="Chicago work trip", start=lambda: TODAY + timedelta(days=3), stops=[{"place": "Chicago", "days": 4, "activities": ["business meetings", "dinners out", "running"]}],
             dressCode="business casual", walking="moderate", luggage="carry-on", laundry=False, list="Work travel"),
        dict(key="japan", name="Japan: Tokyo, Hakone and Kyoto", start=lambda: TODAY + timedelta(days=60), stops=[
            {"place": "Tokyo", "days": 9, "activities": ["sightseeing", "dinners out", "running", "nights out"]},
            {"place": "Hakone", "days": 3, "activities": ["hiking", "swimming or beach"]},
            {"place": "Kyoto", "days": 9, "activities": ["sightseeing", "hiking", "dinners out"]}],
             dressCode="casual", walking="lots", luggage="checked", laundry=True, list=None),
    ],
    "mum": [
        dict(key="beach", name="Cornwall beach weekend", start=lambda: TODAY + timedelta(days=12), stops=[{"place": "St Ives", "days": 3, "activities": ["swimming or beach", "dinners out", "running"]}],
             dressCode="casual", walking="moderate", luggage="carry-on", laundry=False, list="Beach weekend"),
    ],
}


# ---------------------------------------------------------------------------------------------------------------
# Accounts


def sign_in(client, email, password):
    for attempt in range(8):
        status, body = client.call("POST", "/api/auth/signin", {"email": email, "password": password})
        if status == 200:
            return True
        if status == 429:
            time.sleep(10)
            continue
        return False
    return False


def finish_sign_in(client):
    me = client.get("/api/me")
    client.account = me["id"]
    return me


def ensure_admin():
    c = Client("Adam")
    if not sign_in(c, EMAIL, PASSWORD):
        status, body = c.call("POST", "/api/auth/signup", {"code": CODE, "email": EMAIL, "password": PASSWORD, "displayName": "Adam"})
        if status != 200:
            sys.exit(f"Couldn't sign in or sign up {EMAIL}: {status} {body}")
    me = finish_sign_in(c)
    if not me.get("isAdmin"):
        sys.exit(f"{EMAIL} isn't an admin, so it can't invite the family.")
    return c


def ensure_member(admin, name, email):
    c = Client(name)
    if sign_in(c, email, PASSWORD):
        finish_sign_in(c)
        return c
    if RESET:
        return None
    status, invite = admin.call("POST", "/api/admin/invites", {"email": email, "displayName": name})
    if status != 200:
        sys.exit(f"Couldn't invite {email}: {status} {invite}. If the account exists with another password, set CLOAKROOM_SMOKE_PASSWORD to it.")
    c.call("POST", "/api/auth/signup", {"code": invite["code"], "email": email, "password": PASSWORD, "displayName": name}, expect=200)
    finish_sign_in(c)
    log(f"  invited and signed up {name} <{email}>")
    return c


# ---------------------------------------------------------------------------------------------------------------
# Garments


def request_id(person, key):
    return f"demo-seed-{person}-{key}"


def seeded_garments(client):
    """Seeded garments by key: the marker in each garment's notes, or the ID recorded when the seed made it,
    so a piece whose notes someone rewrote is still known."""
    found = {}
    recorded = {g["id"]: key for key, g in state_for(client).get("garments", {}).items()}
    summaries = client.get("/api/garments?status=all")
    for s in summaries:
        d = client.get(f"/api/garments/{s['id']}")
        notes = d.get("notes") or ""
        if MARK in notes and "key:" in notes:
            found[notes.split("key:", 1)[1].split()[0]] = d
        elif d["id"] in recorded:
            found[recorded[d["id"]]] = d
    return found


def wait_ready(client, gid, timeout=240):
    end = time.time() + timeout
    while time.time() < end:
        d = client.get(f"/api/garments/{gid}")
        if any(r["status"] == "ready" for r in d.get("revisions", [])) or d.get("status") == "active":
            return d
        if any(r["status"] == "failed" for r in d.get("revisions", [])) and not any(r["status"] in ("queued", "running", "ready") for r in d.get("revisions", [])):
            return d
        time.sleep(1.5)
    return client.get(f"/api/garments/{gid}")


def label_patch(p, person):
    body = {
        "name": p["name"], "category": p["category"], "color": p["colour"], "pattern": p["pattern"], "formality": p["formality"],
        "seasons": p["seasons"], "occasions": p["occasions"], "fabric": p["fabric"], "size": p["size"], "fit": p["fit"],
        "notes": f"{MARK} key:{p['key']} Seeded demo piece for {person}.",
    }
    if p["brand"]:
        body["brand"] = p["brand"]
    if p["fitNotes"]:
        body["fitNotes"] = p["fitNotes"]
    return body


def create_piece(client, person, p):
    form = [("requestId", request_id(person, p["key"])), ("category", p["category"]), ("name", p["name"]),
            ("photos", (f"{p['key']}.png", draw(p["shape"], p["colour"], p["pattern"], p["alt"], f"{person}-{p['key']}")))]
    # A request id that belonged to a deleted (reset) garment returns 404, so walk
    # deterministic suffixes. That keeps a crashed run idempotent on retry.
    for attempt in range(20):
        rid = request_id(person, p["key"]) + (f"-r{attempt}" if attempt else "")
        form[0] = ("requestId", rid)
        status, created = client.call("POST", "/api/garments", form=form)
        if status == 404:
            continue
        if status != 200:
            break
        gid = created["id"]
        st, _ = client.call("GET", f"/api/garments/{gid}")
        if st == 200:
            return gid, bool(created.get("existing"))
    raise AssertionError(f"[{client.name}] couldn't upload {p['key']}: {status} {created}")


def evidence_of(d):
    # Garment detail nests evidence under identification, next to the shop match it backs up.
    return (d.get("identification") or {}).get("evidence") or []


def receipt_of(p):
    return f"{MARK} Bought {p['bought']}" + (f" for ${p['price']:.2f}" if p["price"] else " (part of the suit)") + (f" from {p['brand']}." if p["brand"] else ".")


WHICH_URLS = [f"https://shop-demo-seed.invalid/products/{slug}" for slug in ("gingham-shirt-light-blue", "gingham-shirt-sky")]


def piece_steps(p):
    return ["labels", "receipt"] + (["which"] if p["state"] == "which" else []) + (["active"] if p["state"] == "active" else [])


def steps_done(client, p, d):
    """Finishing steps that have landed on this piece. Each one runs once: the state file records it, and a step
    that committed before a crash shows in the garment itself. Nothing reruns over what a person changed later."""
    rec = state_for(client).setdefault("garments", {}).get(p["key"])
    done = set(rec["steps"]) if rec and rec.get("id") == d["id"] else set()
    evidence = evidence_of(d)
    if f"key:{p['key']}" in (d.get("notes") or ""):
        done.add("labels")
    if any((e.get("notes") or "").startswith(f"{MARK} Bought") for e in evidence):
        done.add("receipt")
    if set(WHICH_URLS) <= {e.get("url") for e in evidence}:
        done.add("which")
    if d.get("status") != "draft":
        done.add("active")
    return done & set(piece_steps(p))


def record_steps(client, p, gid, done):
    garments = state_for(client).setdefault("garments", {})
    if garments.get(p["key"]) != {"id": gid, "steps": sorted(done)}:
        garments[p["key"]] = {"id": gid, "steps": sorted(done)}
        save_state()


def finish_piece(client, person, p, gid):
    d = wait_ready(client, gid)
    done = steps_done(client, p, d)
    record_steps(client, p, gid, done)
    if "labels" not in done:
        body = label_patch(p, person)
        body["expectedVersion"] = d.get("version")
        status, res = client.call("PATCH", f"/api/garments/{gid}", body)
        if status == 409:
            body.pop("expectedVersion")
            client.call("PATCH", f"/api/garments/{gid}", body, expect=200)
        elif status != 200:
            raise AssertionError(f"[{client.name}] PATCH {p['key']} -> {status} {res}")
        d = client.get(f"/api/garments/{gid}")
        done.add("labels")
        record_steps(client, p, gid, done)
    if "receipt" not in done:
        client.call("POST", f"/api/garments/{gid}/evidence", form=[("kind", "note"), ("notes", receipt_of(p))], expect=(200, 201))
        done.add("receipt")
        record_steps(client, p, gid, done)
    if "which" in piece_steps(p) and "which" not in done:
        urls = {e.get("url") for e in evidence_of(d)}
        for url in WHICH_URLS:
            if url not in urls:
                client.call("POST", f"/api/garments/{gid}/evidence", form=[("kind", "url"), ("url", url)], expect=(200, 201))
        done.add("which")
        record_steps(client, p, gid, done)
    if "active" not in piece_steps(p) or "active" in done:
        return
    ready = [r for r in d.get("revisions", []) if r["status"] == "ready"]
    use_original = zlib.crc32(p["key"].encode()) % 5 == 0
    if ready and not use_original:
        client.call("POST", f"/api/garments/{gid}/revisions/{ready[0]['id']}/approve", expect=(200, 409))
    else:
        client.call("POST", f"/api/garments/{gid}/use-original", expect=(200, 409))
    client.call("POST", f"/api/garments/{gid}/save", expect=200)
    done.add("active")
    record_steps(client, p, gid, done)


def queued_jobs(client):
    return sum(1 for g in client.get("/api/garments?status=all") if g.get("processing") in ("queued", "running"))


def seed_garments(client, person, pieces, existing):
    ids = {}
    todo = []
    for p in pieces:
        if p["key"] in existing:
            ids[p["key"]] = existing[p["key"]]["id"]
            d = existing[p["key"]]
            done = steps_done(client, p, d)
            record_steps(client, p, d["id"], done)
            if done != set(piece_steps(p)):
                todo.append((p, d["id"]))
        else:
            todo.append((p, None))
    created = 0
    batch = 8
    for i in range(0, len(todo), batch):
        chunk = todo[i:i + batch]
        while queued_jobs(client) > 24:
            time.sleep(3)
        for j, (p, gid) in enumerate(chunk):
            if gid is None:
                gid, replayed = create_piece(client, person, p)
                created += 0 if replayed else 1
            chunk[j] = (p, gid)
            ids[p["key"]] = gid
        for p, gid in chunk:
            finish_piece(client, person, p, gid)
        log(f"  {client.name}: {min(i + batch, len(todo))}/{len(todo)} pieces processed")
    return ids, created


def settle_listings(client, ids, pieces):
    """Wait for shop searches to finish, then dismiss their questions on active pieces so Review only holds the drafts."""
    keys = {p["key"]: p for p in pieces}
    end = time.time() + 240
    while time.time() < end:
        summaries = {g["id"]: g for g in client.get("/api/garments?status=all")}
        busy = [g for gid, g in summaries.items() if gid in ids.values() and g.get("listingStatus") == "searching"]
        if not busy:
            break
        time.sleep(4)
    dismissed = 0
    summaries = {g["id"]: g for g in client.get("/api/garments?status=all")}
    for key, gid in ids.items():
        g = summaries.get(gid)
        if g and keys[key]["state"] == "active" and g.get("needsAnswer"):
            if client.call("POST", f"/api/garments/{gid}/skip-identification")[0] == 200:
                dismissed += 1
    return dismissed


# ---------------------------------------------------------------------------------------------------------------
# History, sizes, profile


def seed_outfits(client, person, ids):
    existing = {}
    for o in client.get("/api/outfits"):
        notes = o.get("notes") or ""
        if MARK in notes and "key:" in notes:
            existing[notes.split("key:", 1)[1].split()[0]] = o["id"]
    created = 0
    out = {}
    for key, name, occasion, fav, keys in OUTFITS[person]:
        if key in existing:
            out[key] = existing[key]
            continue
        items = [{"garmentId": ids[k]} for k in keys if k in ids]
        status, body = client.call("POST", "/api/outfits", {"name": name, "occasion": occasion, "favorite": fav, "items": items,
                                                            "notes": f"{MARK} key:{key}", "source": "manual"})
        if status != 200:
            skipped.append(f"{client.name}: outfit '{name}' ({status}: {str(body)[:160]})")
            continue
        out[key] = body["outfit"]["id"]
        created += 1
    return out, created


def seed_wear(client, outfits):
    """One wear event per (outfit, date), each checked on its own so an interrupted run finishes the rest."""
    history = client.get(f"/api/wear?from={TODAY - timedelta(days=400)}&to={TODAY + timedelta(days=1)}")
    have = set()
    for w in history:
        notes = w.get("notes") or ""
        if MARK in notes:
            if "key:" in notes:
                have.add(notes.split("key:", 1)[1].split()[0])
            have.add((str(w.get("outfitId")), str(w.get("date"))[:10]))
    keys = list(outfits)
    count = 0
    ratings = [5, 4, None, 3, None, 4, 5, None, 2, None]
    for i, days_ago in enumerate(range(54, 0, -3)):
        key = keys[(i * 7) % len(keys)]
        rating = ratings[i % len(ratings)]
        when = str(TODAY - timedelta(days=days_ago))
        wear_key = f"wear-{i}"
        if wear_key in have or (str(outfits[key]), when) in have:
            continue
        body = {"date": when, "notes": f"{MARK} key:{wear_key} " + ("Got compliments." if rating == 5 else "Worn out and about.")}
        if rating:
            body["rating"] = rating
        client.call("POST", f"/api/outfits/{outfits[key]}/wore", body, expect=200)
        count += 1
    return count


def seed_sizes(client, person):
    have = set()
    for group in client.get("/api/sizes").get("groups", []):
        for item in group.get("good", []) + group.get("poor", []):
            if item.get("source") == "entered" and MARK in (item.get("notes") or ""):
                have.add((item["category"], item.get("brand")))
    created = 0
    for category, brand, size, fit, notes in SIZES[person]:
        if (category, brand) in have:
            continue
        client.call("POST", "/api/sizes", {"category": category, "brand": brand, "size": size, "fit": fit, "notes": f"{notes + ' ' if notes else ''}{MARK}"}, expect=(200, 201))
        created += 1
    return created


def seed_profile(client, person):
    current = client.get("/api/profile")
    want = PROFILES[person]
    liked = list(dict.fromkeys((current.get("likedColors") or []) + want["likedColors"]))
    avoided = list(dict.fromkeys((current.get("avoidedColors") or []) + want["avoidedColors"]))
    measures = {m["name"]: m["value"] for m in current.get("measurements") or []}
    for m in want["measurements"]:
        measures.setdefault(m["name"], m["value"])
    body = {"likedColors": liked, "avoidedColors": avoided, "measurements": [{"name": k, "value": v} for k, v in measures.items()]}
    if liked == (current.get("likedColors") or []) and avoided == (current.get("avoidedColors") or []) and len(measures) == len(current.get("measurements") or []):
        return False
    client.call("PATCH", "/api/profile", body, expect=200)
    return True


# ---------------------------------------------------------------------------------------------------------------
# Trips, packing lists, shares


def list_items(name):
    return [{"label": label, "quantity": q, "activity": a} for label, q, a in PACKING_LISTS[name]]


def same_items(lst, name):
    key = lambda i: (i.get("label"), i.get("quantity"), i.get("activity"))
    return sorted(map(key, lst.get("items") or [])) == sorted(map(key, list_items(name)))


def seeded_lists(client):
    """Packing lists this script made, by the IDs it recorded. A list it has no record of is never treated as seeded.

    Packing lists carry no notes or request id, so a POST whose response was lost can't be replayed. Before each
    POST the seed records the IDs of same-name lists that already exist. A list that appears after that, with
    that name and exactly the seed's items, is the one the lost POST made, and it's adopted here."""
    st = state_for(client)
    recorded = st.setdefault("packingLists", {})
    pending = st.setdefault("pendingLists", {})
    current = client.get("/api/packing-lists")
    ids = {l["id"] for l in current}
    for name in [n for n, lid in recorded.items() if lid not in ids]:
        del recorded[name]
    for name, before in list(pending.items()):
        if name in recorded:
            del pending[name]
            continue
        fresh = [l for l in current if l["name"] == name and l["id"] not in before]
        matches = [l for l in fresh if same_items(client.get(f"/api/packing-lists/{l['id']}"), name)]
        if len(matches) == 1 and len(fresh) == 1:
            recorded[name] = matches[0]["id"]
            del pending[name]
        elif not fresh:
            del pending[name]
    save_state()
    return dict(recorded)


def seed_packing_lists(client, names):
    have = seeded_lists(client)
    pending = state_for(client)["pendingLists"]
    current = client.get("/api/packing-lists")
    created = 0
    for name in names:
        if name in have:
            continue
        if name in pending:
            skipped.append(f"{client.name}: a '{name}' list appeared after an interrupted run but its items changed, so it's left alone")
            continue
        if any(l["name"] == name for l in current):
            skipped.append(f"{client.name}: a packing list called '{name}' already exists and isn't one this script made, so it's left alone")
            continue
        pending[name] = sorted(l["id"] for l in current if l["name"] == name)
        save_state()
        _, body = client.call("POST", "/api/packing-lists", {"name": name, "items": list_items(name)}, expect=(200, 201))
        have[name] = body["id"]
        state_for(client)["packingLists"][name] = body["id"]
        del pending[name]
        save_state()
        created += 1
    return have, created


def seed_trips(client, person, lists):
    out = {}
    created = 0
    before = {t["id"] for t in client.get("/api/trips")}
    recorded = state_for(client).setdefault("trips", {})
    for t in TRIPS.get(person, []):
        body = {"name": t["name"], "startDate": str(t["start"]()), "stops": t["stops"], "dressCode": t["dressCode"], "walking": t["walking"],
                "luggage": t["luggage"], "laundry": t["laundry"], "requestId": request_id(person, f"trip-{t['key']}")}
        _, trip = client.call("POST", "/api/trips", body, expect=200)
        tid = trip["id"]
        out[t["key"]] = tid
        if recorded.get(t["key"]) != tid:
            recorded[t["key"]] = tid
            save_state()
        if tid not in before:
            created += 1
        # A replayed request id returns the trip, and any step an interrupted run didn't finish runs now. A step
        # that finished, recorded here or visible on the trip, never runs again, so what a person removed stays gone.
        steps = state_for(client).setdefault("tripSteps", {})
        done = set(steps.get(t["key"], {}).get("steps", [])) if steps.get(t["key"], {}).get("id") == tid else set()
        entries = client.get(f"/api/trips/{tid}").get("entries") or []
        if any(e.get("kind") == "outfit" for e in entries):
            done.add("generate")
        if t["list"] and any(e.get("reason") == f"From your {t['list']} list." for e in entries):
            done.add("list")
        if "generate" not in done:
            client.call("POST", f"/api/trips/{tid}/generate", expect=200)
            done.add("generate")
        if t["list"] and t["list"] in lists and "list" not in done:
            client.call("POST", f"/api/trips/{tid}/packing-lists/{lists[t['list']]}", expect=200)
            done.add("list")
        if steps.get(t["key"]) != {"id": tid, "steps": sorted(done)}:
            steps[t["key"]] = {"id": tid, "steps": sorted(done)}
            save_state()
    return out, created


def seed_share(owner, kind, resource_id, grantee_email):
    for s in owner.get("/api/shares"):
        if str(s.get("resourceId")) == str(resource_id):
            return 0
    owner.call("POST", "/api/shares", {"type": kind, "resourceId": resource_id, "email": grantee_email}, expect=200)
    return 1


# ---------------------------------------------------------------------------------------------------------------
# Reset


def reset(client, person):
    counts = {}
    seeded_outfit_ids = set()
    for o in client.get("/api/outfits"):
        if MARK in (o.get("notes") or ""):
            seeded_outfit_ids.add(o["id"])
    trips_now = {t["id"]: t for t in client.get("/api/trips")}
    recorded_trips = state_for(client).setdefault("trips", {})
    trip_ids = {tid for tid in recorded_trips.values() if tid in trips_now}
    for t in TRIPS.get(person, []):
        if recorded_trips.get(t["key"]) in trip_ids or not any(x["name"] == t["name"] for x in trips_now.values()):
            continue
        # No record of this trip's ID here, so ask the API: replaying the seed's request id returns the seeded
        # trip. If none exists, the replay makes a fresh one, which is ours to delete straight away.
        _, trip = client.call("POST", "/api/trips", {"name": t["name"], "startDate": str(t["start"]()), "stops": t["stops"],
                                                     "requestId": request_id(person, f"trip-{t['key']}")}, expect=200)
        if trip["id"] in trips_now:
            trip_ids.add(trip["id"])
        else:
            client.call("DELETE", f"/api/trips/{trip['id']}", expect=(200, 204, 404))
    for s in client.get("/api/shares"):
        if s.get("resourceId") in seeded_outfit_ids | trip_ids:
            client.call("DELETE", f"/api/shares/{s['id']}", expect=(200, 204))
    wear = [w for w in client.get(f"/api/wear?from={TODAY - timedelta(days=400)}&to={TODAY + timedelta(days=1)}") if MARK in (w.get("notes") or "")]
    for w in wear:
        client.call("DELETE", f"/api/wear/{w['id']}", expect=(200, 204, 404))
    counts["wear"] = len(wear)
    for oid in seeded_outfit_ids:
        client.call("DELETE", f"/api/outfits/{oid}", expect=(200, 204, 404))
    counts["outfits"] = len(seeded_outfit_ids)
    for tid in trip_ids:
        client.call("DELETE", f"/api/trips/{tid}", expect=(200, 204, 404))
    counts["trips"] = len(trip_ids)
    state_for(client)["trips"] = {}
    state_for(client)["tripSteps"] = {}
    lists = seeded_lists(client)
    for lid in lists.values():
        client.call("DELETE", f"/api/packing-lists/{lid}?confirm=true", expect=(200, 204, 404))
    counts["packing lists"] = len(lists)
    state_for(client)["packingLists"] = {}
    save_state()
    sizes = 0
    for group in client.get("/api/sizes").get("groups", []):
        for item in group.get("good", []) + group.get("poor", []):
            if item.get("source") == "entered" and MARK in (item.get("notes") or "") and item.get("entryId"):
                client.call("DELETE", f"/api/sizes/{item['entryId']}", expect=(200, 204, 404))
                sizes += 1
    counts["sizes"] = sizes
    garments = seeded_garments(client)
    for d in garments.values():
        client.call("DELETE", f"/api/garments/{d['id']}?confirm=true", expect=(200, 204, 404))
    counts["garments"] = len(garments)
    state_for(client)["garments"] = {}
    save_state()
    return counts


# ---------------------------------------------------------------------------------------------------------------


def main():
    started = time.time()
    log(f"Cloakroom demo seed against {BASE}{' (reset)' if RESET else ''}")
    adam = ensure_admin()
    family = {"adam": (adam, ADAM, EMAIL)}
    for person, name, email, pieces in (("mum", "Mum", "mum@example.com", MUM), ("dad", "Dad", "dad@example.com", DAD)):
        c = ensure_member(adam, name, email)
        if c:
            family[person] = (c, pieces, email)
        else:
            skipped.append(f"{name}: no account at {email}, nothing to reset")

    if RESET:
        for person, (client, _, _) in family.items():
            counts = reset(client, person)
            log(f"{client.name}: deleted " + ", ".join(f"{v} {k}" for k, v in counts.items()))
        log("Style profiles are left as they are: the colours and measurements the seed added stay.")
        for s in skipped:
            log("skipped:", s)
        return

    summary = {}
    for person, (client, pieces, _) in family.items():
        log(f"{client.name}: garments")
        existing = seeded_garments(client)
        ids, created = seed_garments(client, person, pieces, existing)
        summary[person] = {"pieces": len(ids), "new pieces": created}
    for person, (client, pieces, _) in family.items():
        existing = seeded_garments(client)
        ids = {k: d["id"] for k, d in existing.items()}
        summary[person]["drafts"] = sum(1 for p in pieces if p["state"] != "active")
        summary[person]["questions dismissed"] = settle_listings(client, ids, pieces)
        outfits, n = seed_outfits(client, person, ids)
        summary[person]["outfits"] = len(outfits)
        summary[person]["new outfits"] = n
        summary[person]["new wear events"] = seed_wear(client, outfits)
        summary[person]["new sizes"] = seed_sizes(client, person)
        summary[person]["profile updated"] = seed_profile(client, person)
        list_names = {"adam": ["Beach weekend", "Ski trip", "Work travel"], "mum": ["Beach weekend"]}.get(person, [])
        lists, n = seed_packing_lists(client, list_names)
        summary[person]["new packing lists"] = n
        trips, n = seed_trips(client, person, lists)
        summary[person]["trips"] = len(trips)
        summary[person]["new trips"] = n
        family[person] = (client, pieces, family[person][2], outfits, trips)

    mum = family.get("mum")
    if mum:
        summary["mum"]["new shares"] = seed_share(mum[0], "outfit", mum[3]["beach"], EMAIL) if "beach" in mum[3] else 0
        summary["adam"]["new shares"] = seed_share(adam, "trip", family["adam"][4]["japan"], "mum@example.com")

    log("")
    log(f"Done in {time.time() - started:.0f}s")
    for person, counts in summary.items():
        log(f"  {family[person][0].name}: " + ", ".join(f"{k} {v}" for k, v in counts.items()))
    for s in skipped:
        log("  skipped:", s)


if __name__ == "__main__":
    main()
