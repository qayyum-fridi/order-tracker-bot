"""Makes the voice notes (OpenAI speech) and pictures (Chromium) of LiveShopkeeperEndToEndTests. Files already there are kept.

    OPENAI_API_KEY=... python3 scripts/live_e2e_fixtures.py
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import mvp_e2e_media as media  # noqa: E402

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tests", "OrderTrackerBot.Tests", "Fixtures", "LiveE2E")
VOICES = {
    # Written in Roman Urdu: from Urdu script the voice says "taintees" (33) for "paintees" (35).
    "order_correction.ogg": "Bilal ka order likhein Faisalabad ka, ek Khaddar suit, battees sau... nahi sorry, paintees sau likhein, delivery mila ke",
}


def swatch(color, name):
    return f"<span style='display:inline-block;text-align:center;margin-right:18px;font-size:17px'><i style='display:block;width:44px;height:44px;border-radius:50%;background:{color};border:1px solid #999'></i>{name}</span>"


def size(s):
    return f"<span style='border:1px solid #333;padding:9px 18px;margin-right:10px;font-size:20px'>{s}</span>"


ROWS = [("01/12", "چینی ۲ بوری", "14000", ""), ("01/12", "نقد فروخت", "", "8500"), ("02/12", "دکان کا کرایہ", "25000", ""), ("02/12", "ادھار واپسی اسلم", "", "3000"),
        ("03/12", "بجلی کا بل", "6200", ""), ("03/12", "نقد فروخت", "", "11200"), ("04/12", "مزدوری", "1500", ""), ("04/12", "نقد فروخت", "", "9700"),
        ("05/12", "چائے پانی", "450", ""), ("05/12", "نقد فروخت", "", "7800"), ("06/12", "رکشہ کرایہ", "600", ""), ("06/12", "نقد فروخت", "", "10400")]
PICTURES = {
    "catalog_variants.png":
        "<div style='display:flex;font-family:sans-serif;padding:26px'><div style='width:330px;height:500px;background:linear-gradient(160deg,#7b1e3a,#c65a7c);border-radius:6px;position:relative'>"
        "<div style='position:absolute;left:105px;top:60px;width:120px;height:330px;background:#f3d9c8;clip-path:polygon(25% 0,75% 0,100% 25%,85% 32%,100% 100%,0 100%,15% 32%,0 25%)'></div></div>"
        "<div style='padding-left:34px'><div style='color:#777;font-size:16px'>Home / Women / Kurtis</div><h1 style='font-size:32px;margin:10px 0'>Embroidered Lawn Kurti</h1>"
        "<div style='color:#666;font-size:18px'>SKU: ELK-204</div><h2 style='font-size:30px;color:#b3123b'>Rs. 2,950</h2><p style='font-size:19px'>Color</p>"
        + swatch("#7b1e3a", "Maroon") + swatch("#1f4e3d", "Green") + swatch("#1c2f5c", "Navy") + swatch("#111", "Black") +
        "<p style='font-size:19px'>Size</p>" + size("S") + size("M") + size("L") +
        "<div style='margin-top:34px;background:#111;color:#fff;padding:14px 60px;display:inline-block;font-size:20px'>ADD TO CART</div></div></div>",
    "receipt_easypaisa.png":
        "<div style='background:#e8f7ee;padding:34px;font:28px sans-serif;height:560px'><h2 style='color:#0a8f4a;margin:0'>easypaisa</h2><p>&#10004; Transaction Successful</p>"
        "<h1 style='margin:8px 0'>Rs. 6,600.00</h1>Sent to: Ayesha Collection<br>0345 *** 4567<br><br>From: Ayesha<br>Fee: Rs. 0.00<br>TID: 38291045517<br>23 Dec 2026, 04:12 PM</div>",
    "ledger_roznamcha.png":
        "<div dir='rtl' style='background:repeating-linear-gradient(#fffdf0 0 38px,#9cc3e6 38px 40px);padding:8px 24px;font:italic 24px cursive;color:#1a2a80;transform:rotate(-1deg)'>"
        "<b>روزنامچہ دسمبر ۲۰۲۶</b><table style='width:100%;border-collapse:collapse'><tr style='height:40px'><th>تاریخ</th><th>تفصیل</th><th>خرچ</th><th>آمدن</th></tr>"
        + "".join("<tr style='height:40px'>" + "".join(f"<td style='border-left:2px solid #d66;padding:0 12px'>{c}</td>" for c in r) + "</tr>" for r in ROWS) + "</table></div>",
}

if __name__ == "__main__":
    os.makedirs(OUT, exist_ok=True)
    media.CHAT = "{1}"  # the pictures below are whole pages, not chat screenshots
    before = set(os.listdir(OUT))
    media.main(OUT, voices=VOICES, chats=PICTURES)
    for extra in {"v_silence.ogg", "big.png"} - before:  # files of the other suite
        os.remove(os.path.join(OUT, extra))
