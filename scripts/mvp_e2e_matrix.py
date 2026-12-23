"""The common-shopkeeper matrix: 7 kinds of shop x 3 languages, everyday wording (no commands, no commas), typed, spoken and as a screenshot.

Each step ends as PASS, ASKED (the bot asked or did not understand, nothing wrong is saved) or WRONG (something wrong was saved, or a wrong
answer given as if right). WRONG is the one that costs a seller money.
"""
import time

# key: (menu number, [(name, price, cost, stock) x2], the same two names as an Urdu speaker says them)
KINDS = {
    "clothing": ("1", [("Lawn Suit", 3500, 2500, 20), ("Khaddar Shawl", 2200, 1500, 12)], ["لان سوٹ", "کھدر شال"]),
    "grocery": ("2", [("Basmati Rice", 1650, 1450, 40), ("Cooking Oil", 2800, 2500, 25)], ["باسمتی رائس", "کوکنگ آئل"]),
    "beauty": ("3", [("Face Wash", 850, 500, 30), ("Matte Lipstick", 1200, 700, 24)], ["فیس واش", "میٹ لپ اسٹک"]),
    "electronics": ("4", [("Fast Charger", 2200, 1500, 15), ("Power Bank", 4500, 3300, 10)], ["فاسٹ چارجر", "پاور بینک"]),
    "food": ("5", [("Chocolate Cake", 2500, 1400, 12), ("Chicken Biryani", 1400, 900, 20)], ["چاکلیٹ کیک", "چکن بریانی"]),
    "hardware": ("6", [("Flood Light", 2200, 1700, 30), ("Wall Paint", 5800, 4600, 16)], ["فلڈ لائٹ", "وال پینٹ"]),
    "general": ("7", [("Gift Box", 1500, 1000, 20), ("Leather Wallet", 2000, 1300, 18)], ["گفٹ باکس", "لیدر والٹ"]),
}
T = {
    "roman": dict(product="bhai {p} add kar do {price} rupay ka hai {n} pieces pare hain", order="{b} ko 2 {p} bhejne hain number {ph} address Model Town Lahore",
                  stock="{p} kitne bache hain", ship="{b} wala order bhej diya hai", expense="aaj chai pe 200 lag gaye", paid="{b} ne sare paise de diye",
                  today="aaj kitne ki sale hui", cancel="{b} ka order cancel kar do", buyers=("Nadia", "Farah", "Kashif"), money="rate"),
    "english": dict(product="pls add {p} its {price} rupees i have {n} pieces", order="{b} wants 2 {p} her number is {ph} send to Model Town Lahore",
                    stock="how many {p} are left", ship="i have sent {b}'s order", expense="spent 200 on tea today", paid="{b} paid all the money",
                    today="how much sale today", cancel="please cancel {b}'s order", buyers=("Nadia", "Farah", "Kashif"), money="price"),
    "urdu": dict(product="بھائی {p} شامل کر دو {price} روپے کا ہے {n} پیس پڑے ہیں", order="{b} کو 2 {p} بھیجنے ہیں نمبر {ph} پتہ ماڈل ٹاؤن لاہور",
                 stock="{p} کتنے بچے ہیں", ship="{b} والا آرڈر بھیج دیا ہے", expense="آج چائے پر 200 لگ گئے", paid="{b} نے سارے پیسے دے دیے",
                 today="آج کتنے کی سیل ہوئی", cancel="{b} کا آرڈر کینسل کر دو", buyers=("نادیہ", "فرح", "کاشف"), money="قیمت"),
}
SPOKEN = {
    "roman": "فرح کو تین {u} بھیجنے ہیں، نمبر زیرو تین زیرو ایک، دو تین چار، پانچ چھ سات آٹھ، ایڈریس گلبرگ لاہور",
    "urdu": "فرح کو تین {u} بھیجنے ہیں، نمبر زیرو تین زیرو ایک، دو تین چار، پانچ چھ سات آٹھ، پتہ گلبرگ لاہور",
    "english": "Farah wants three {p}, her number is zero three zero one, two three four, five six seven eight, send it to Gulberg Lahore",
}
PICTURE = {
    "roman": "Salam bhai 1 {p} chahiye. Kashif 03021234567 Johar Town Lahore",
    "english": "Hi I need 1 {p}. Kashif 03021234567 Johar Town Lahore",
    "urdu": "سلام بھائی 1 {p} چاہیے۔ کاشف 03021234567 جوہر ٹاؤن لاہور",
}


HINTS = {  # the bot's own "what do you want to do?" buttons
    "add product": ["Naya product", "New product", "نیا پروڈکٹ"], "order": ["Naya order", "New order", "نیا آرڈر"], "expense": ["Kharcha", "expense", "خرچہ"],
    "shipped": ["shipped", "Bhej", "بھیج"], "paid": ["paid", "Paisa", "payment", "ادائیگی"], "cancel order": ["Cancel karein", "Cancel order", "کینسل", "منسوخ"],
    "stock question": [], "sale today": []}


def media(lang):
    """(voice texts, chat screenshots) this language needs; roman and urdu sellers say the same sentence, so they share the files."""
    say = "english" if lang == "english" else "urdu"
    voices = {f"q_{say}_{k}.ogg": SPOKEN[say].format(p=v[1][1][0], u=v[2][1]) for k, v in KINDS.items()}
    return voices, {f"q_{lang}_{k}.png": PICTURE[lang].format(p=v[1][0][0]) for k, v in KINDS.items()}


def shop_run(s, lang, kind, onboard, digits, save, yes):
    number, ((p1, r1, c1, n1), (p2, r2, c2, n2)), _ = KINDS[kind]
    w = T[lang]
    b1, b2, b3 = w["buyers"]
    rows = []

    def step(intent, how, steps, good, wrong, confirm=True):
        """good(): the right thing is in the books / the reply; wrong(): something wrong is."""
        s.run(*steps)
        took, taps = s.last_secs, 0
        if confirm and not good():
            for _ in range(3):  # what a person does: tap the button that names the job, else Save / Yes
                tap = next((t for t in (("tap", HINTS[intent]), save, yes) if t[1] and s.find_tap(t[1])), None)
                if tap is None:
                    break
                s.do(tap)
                taps += 1
                if good():
                    break
        trace = list(s.trace)
        state = "PASS" if good() else "WRONG" if wrong() else "ASKED"
        rows.append({"lang": lang, "kind": kind, "intent": intent, "how": how, "state": state, "secs": round(took, 1), "taps": taps, "trace": trace})
        s.run("cancel")
        if s.has("cancel karna chahte", "want to cancel this", "منسوخ کرنا چاہتے"):
            s.do(("tap", ["cancel karein", "cancel it", "منسوخ", "ہاں"]))
        return state

    name = {"roman": "Bismillah Store", "english": "City Store", "urdu": "بسم اللہ اسٹور"}[lang]
    onboard(s, lang, name, number)
    rows.append({"lang": lang, "kind": kind, "intent": "setup", "how": "tap", "state": "PASS" if s.seller().get("OnboardingComplete") == 1 else "ASKED", "secs": 0, "trace": list(s.trace)})
    step("add product", "text", [w["product"].format(p=p1, price=r1, n=n1)], lambda: s.price(p1) == r1 and s.stock(p1) == n1, lambda: bool(s.products()))
    s.run(f"{p1} - {r1}, cost {c1}, stock {n1}", "yes", f"{p2} - {r2}, cost {c2}, stock {n2}", "yes", f"stock {p1} {n1}", "yes")

    def booked(buyer, item, qty, total, phone):
        o = s.order(buyer)
        return bool(o) and o["Items"] == {item: qty} and o["Total"] == total and digits(o["CPhone"]) == phone

    def bad_order(count, buyer, *a):
        return len(s.orders()) > count and not booked(buyer, *a)
    a1, a2, a3 = (p1, 2, 2 * r1, "03001234567"), (p2, 3, 3 * r2, "03012345678"), (p1, 1, r1, "03021234567")
    step("order", "text", [w["order"].format(b=b1, p=p1, ph=a1[3])], lambda: booked(b1, *a1), lambda: bad_order(0, b1, *a1))
    if not s.order(b1):
        s.run(f"{b1}, 2 {p1}, {a1[3]}, Model Town Lahore", "yes")
    n = len(s.orders())
    say = "english" if lang == "english" else "urdu"
    spoken = lambda: next((True for b in {b2, "Farah", "فرح", "فرہ", "Farha"} if booked(b, *a2)), False)
    step("order", "voice", [("voice", f"q_{say}_{kind}.ogg")], spoken, lambda: len(s.orders()) > n and not spoken())
    n = len(s.orders())
    pic = lambda: any(booked(b, *a3) for b in (b3, "Kashif", "کاشف"))
    step("order", "image", [("img", f"q_{lang}_{kind}.png", "order")], pic, lambda: len(s.orders()) > n and not pic())
    left = str(s.stock(p1))
    step("stock question", "text", [w["stock"].format(p=p1)], lambda: s.has(p1) and left in s.text, lambda: False, False)
    step("expense", "text", [w["expense"]], lambda: s.expenses() == [200], lambda: bool(s.expenses()))
    st = lambda: s.order(b1)["Status"] if s.order(b1) else None
    step("shipped", "text", [w["ship"].format(b=b1)], lambda: st() == 1, lambda: any(o["Status"] != 0 for o in s.orders()))
    step("paid", "text", [w["paid"].format(b=b1)], lambda: s.order(b1) and s.order(b1)["PaymentStatus"] == 1, lambda: any(o["PaymentStatus"] == 1 for o in s.orders() if o["Id"] != (s.order(b1) or {}).get("Id")))
    total = f"{int(sum(o['Total'] for o in s.orders() if o['Status'] < 3)):,}"
    step("sale today", "text", [w["today"]], lambda: s.has(total), lambda: False, False)
    before = {o["Id"]: o["Status"] for o in s.orders()}
    asked = []

    def cancelled():
        if not asked:  # the first reply must be a question, not a cancelled order
            asked.append(all(o["Status"] == before[o["Id"]] for o in s.orders()))
        return asked[0] and st() == 3
    step("cancel order", "text", [w["cancel"].format(b=b1)], cancelled, lambda: not asked[0] or any(o["Status"] == 3 for o in s.orders() if b1 not in o["CName"]))
    return rows


def table(rows, key):
    out = {}
    for r in rows:
        out.setdefault(r[key] if isinstance(key, str) else " / ".join(r[k] for k in key), []).append(r)
    lines = []
    for k, v in out.items():
        secs = sorted(x["secs"] for x in v if x["secs"])
        c = {s: sum(x["state"] == s for x in v) for s in ("PASS", "ASKED", "WRONG")}
        lines.append((k, len(v), c["PASS"], c["ASKED"], c["WRONG"], f"{100 * c['PASS'] / len(v):.0f}%", secs[len(secs) // 2] if secs else 0, secs[int(len(secs) * .95)] if secs else 0))
    return lines
