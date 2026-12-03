# اپ ڈیٹ: اصل ماڈل پر چلا کر تصدیق شدہ نتیجہ (یہ حصہ پچھلے اندازوں پر مقدم ہے)

ماحول: بوٹ لوکل چلایا (.NET 8)، اصل OpenAI (`gpt-4o-mini`) ، `ModelFirst=on`، آن بورڈنگ مکمل، **ٹیکسٹ** کی صورت میں لائنیں بھیجیں۔ پچھلی وجوہات A (کلید خالی) اور B (ModelFirst آف) **رد ہوئیں**۔ ماڈل کال کام کر رہی ہے۔

## ماڈل نے اصل میں کیا واپس کیا (RAW JSON سے)

| لائن | متوقع | ماڈل نے دیا | نتیجہ |
|---|---|---|---|
| 1 shawl | sell 2200, cost 1500, stock 12 | sell **250**, cost 1500, stock 12 + **اضافی `add_stock`** | فیل، کچھ save نہیں |
| 2 lawn suit | sell 3500, cost 2600, stock 20 | sell **500**, cost **None**, stock 20 + **اضافی `add_stock`** | فیل |
| 3 kurta | 1800 / 1200 / 15 | 1800 / 1200 / 15 درست + اضافی `clarify` | ماڈل درست، انجن نے ڈرافٹ روک لیا |
| 4 dupatta | 650, cost خالی | **600**, cost خالی + اضافی `clarify` | فیل |

## جڑ کی وجوہات (تصدیق شدہ)
1. **اردو الفاظ میں بولی گئی رقم غلط پڑھی جاتی ہے:** "بائیس سو" (2200) → 250، "پینتیس سو" (3500) → 500، "ساڑھے چھ سو" (650) → 600۔ ماڈل `gpt-4o-mini` اردو/رومن اردو اعداد کے الفاظ میں کمزور ہے۔ پرامپٹ ماڈل کو کہتا ہے "Amounts spoken in words become digits"، یعنی رقم ماڈل کے بھروسے پر ہے۔ ریپو میں ڈیٹرمنسٹک `SpokenNumbers.cs` موجود ہے مگر وہ صرف بعد میں جانچ کے طور پر استعمال ہوتا ہے، رقم نکالنے کے لیے نہیں۔
2. **حفاظتی جانچ نے غلط قیمت کو save ہونے سے روکا (یہ ٹھیک ہے)، مگر نتیجہ ناکامی ہے:** جواب "yeh baat mujhe saaf nahi mili: 250" یہی ہے۔ یعنی ڈیٹا خراب نہیں ہوا، لیکن کام بھی نہیں ہوا۔
3. **ماڈل ایک جملے پر دو action دیتا ہے** (`add_product` + `add_stock` ، یا `add_product` + `clarify`)۔ `FoldStockIntoNewProducts` (`ConversationEngine.ModelFirst.cs:~179`) صرف اس صورت میں stock کو ضم کرتا ہے جب `add_product` میں stock خالی ہو (`p.Stock is null`)۔ یہاں ماڈل نے stock دونوں میں بھرا، اس لیے ضم نہیں ہوتا۔ پھر `add_stock` ایسے پروڈکٹ پر چلتا ہے جو ابھی موجود نہیں ہوتا اور جواب آتا ہے: `"khaddar shawl" catalog mein nahi mila`۔
4. **اضافی `clarify` سے بات اٹک جاتی ہے:** کرٹا اور دوپٹہ پر ماڈل کا ڈیٹا ٹھیک یا قریب ٹھیک تھا، مگر ساتھ آنے والا بے معنی `clarify` ("kya aap is product ka stock/cost bhi daalna chahte hain?") ایک کھلا سوال بنا دیتا ہے، اور اگلی لائن "پارک" ہو جاتی ہے ("Aap ki nayi baat yaad rakh li hai…")۔ یوں پوری کہانی ٹوٹ جاتی ہے۔
5. **زنجیری اثر:** فیز 1 میں پروڈکٹ نہ بنیں تو فیز 2/3/4 (گاہک، آرڈر، stock، intent traps) کی ساری لائنیں ان پر ٹکی ہیں، اس لیے خود بخود فیل ہوتی ہیں۔ اسی لیے نتیجہ "کچھ بھی نہیں چلا" جیسا نظر آتا ہے۔

## ایک اور مسئلہ جو دیکھا گیا
آن بورڈنگ کے دوران پہلا ہی پیغام زبان کے انتخاب میں کھا لیا جاتا ہے (وائس لائن 1 "Roman Urdu" کے انتخاب کے طور پر پڑھی گئی)۔ ٹیسٹ میں "reset account → سیٹ اپ مکمل" کے بعد ہی لائن 1 بھیجنی چاہیے: زبان، پھر دکان کا نام، پھر دکان کی قسم، پھر "delivery بھی؟" کا جواب۔ کسی بھی سیٹ اپ سوال کے جواب میں غلطی سے بھیجی گئی لائن یا تو گاہک بن جاتی ہے ("Zilon Cloth House" کو `add_customer` پڑھا گیا) یا ضائع ہو جاتی ہے۔

## بہتری (ترجیح کے لحاظ سے)
1. **رقم ڈیٹرمنسٹک کوڈ سے نکالیں:** `SpokenNumbers` سے ٹرانسکرپٹ کی رقوم نکال کر ماڈل کو ہدایت دیں یا ماڈل کی نکالی ہوئی قیمت کو انہی رقوم سے بدل دیں جب وہ نہ ملے۔ ماڈل کو اعداد کے الفاظ سے آزاد کریں۔ (ہدایت: CLAUDE.md کے مطابق پیسے/ریاضی AI سے نہیں ہونی چاہیے۔)
2. **`FoldStockIntoNewProducts` کو درست کریں:** `add_product` اور `add_stock` ایک ہی نام پر ہوں تو stock کی قیمت پہلے سے بھری ہونے پر بھی add_stock کو ہٹا دیں۔
3. **filler `clarify` کو ڈراپ کریں** جب اس کے ساتھ ایک اصل action ہو (`DropCopiedQuestions` صرف نقل شدہ سوال ہٹاتا ہے)۔
4. بڑا ماڈل (`gpt-4o`) آزمائیں: `TurnUnderstandingEval` میں یہی چار لائنیں رکھ کر دونوں ماڈل کا موازنہ کریں۔
5. تعیناتی سے پہلے 40 لائنوں کا eval بطور گیٹ۔

## بازار کا فیصلہ
ابھی بیچنے کے قابل نہیں: فیز 1 (کیٹلاگ) ہی پاس نہیں ہوتا۔ مگر خرابی محدود اور ٹھیک ہو سکنے والی ہے (اعداد کے الفاظ + ایک ضم کرنے والی شرط + اضافی clarify)، پورا ڈیزائن بنیادی طور پر خراب نہیں۔ یاد رہے: میں نے صرف ٹیکسٹ پر ابتدائی 4 لائنیں چلائیں؛ باقی 36 لائنیں اور وائس/تصویر ابھی نہیں چلے۔

---

# Voice MVP ٹیسٹ: 40 میں سے 0 پاس — تجزیہ (کوڈ پڑھ کر، بغیر چلائے)

**حیثیت:** یہ رپورٹ صرف کوڈ پڑھ کر بنی ہے۔ بوٹ چلایا نہیں گیا (اس ماحول میں `dotnet` نہیں)، اور آپ کے ٹیسٹ کے اصل جوابات/لاگ میرے پاس نہیں۔ جو چیز ثابت ہے اسے "ثابت" اور جو اندازہ ہے اسے "اندازہ" لکھا ہے۔

## 1. پیغام کا راستہ (ٹیکسٹ)

`ConversationEngine.HandleIncomingCoreAsync` → `HandleIdleCoreAsync` (ترتیب):

| # | مرحلہ | فائل |
|---|---|---|
| 1 | Mid-flow state (Yes/No، گم فیلڈ، آن بورڈنگ، قیمت کا انتظار) سب سے پہلے | `ConversationEngine.cs` |
| 2 | `TurnGate.DecideTyped`: صرف "واپس لیا" والے جملے رد کرتا ہے | `TurnDecision.cs` |
| 3 | چھوٹے fixed راستے: قیمت کا انتظار، بارکوڈ، پکڑے ہوئے آرڈر | `ConversationEngine.cs:~650-690` |
| 4 | **`TryModelFirstAsync`** (`Features:ModelFirst = on`) | `ConversationEngine.ModelFirst.cs:24` |
| 5 | ورنہ `CommandParser.TryParse` (fixed کمانڈ) | `CommandParser.cs` |
| 6 | ورنہ `HandleFreeformMessageAsync` → `_ai.AnalyzeMessageAsync` → intent catalog → "samajh nahi aaya" | `ConversationEngine.OrderFlow.cs:69` |

**ModelFirst کا اندرونی بہاؤ:**
1. `_turnInterpreter is null` یا ModelFirst آف ہو تو `false` (پرانا راستہ)۔
2. fixed کمانڈ (`orders today`) ہو تو ماڈل نہیں بلایا جاتا۔
3. `OpenAiTurnInterpreter.UnderstandAsync`: **ایک** کال، strict-schema، `gpt-4o-mini`، temperature 0۔ ماڈل بند فہرست سے ایک action چنتا ہے (create_order, add_product, edit_product, add_stock, show_catalog, add_customer, edit_customer, show_customer, edit_order, update_status, cancel_order, how_to, clarify, undo, show_summary, out_of_scope …) اور ہر action کو `score` 0-10 دیتا ہے۔
4. `ConversationPipeline.Analyze` → امیدوار/خانے جانچتا ہے۔
5. `TryAskWhichActionAsync`: score کم ہو یا دو action قریب ہوں تو tap سے پوچھتا ہے۔
6. `CanRunAsync` / `TryGuideAsync`: گم تفصیل پر سوال۔
7. `RunTurnActionAsync`: **انجن** اپنے پرانے handlers چلاتا ہے؛ ماڈل ڈیٹا نہیں لکھتا۔ خطرناک (cancel، delete، update_status، آواز سے) Yes/No مانگتے ہیں (`ActionRisk.RiskyCommands`)۔

## 2. وائس کا راستہ
`ConversationEngine.Media.cs`: آڈیو ڈاؤن لوڈ → `_transcriber.TranscribeAsync` (OpenAI، `OpenAiAudioTranscriber`) → دوسری رائے (`TranscribeSecondOpinionAsync`) → ٹرانسکرپٹ اسی `TryModelFirstAsync` میں (`fromVoice: true`)، echo ("🎤 Maine suna: …") صرف تب جب action چلنے والا ہو۔ **ٹرانسکرپشن کا نتیجہ وہی ٹیکسٹ راستہ ہے؛ اس لیے ٹیکسٹ فیل ہو تو وائس لازماً فیل ہو گا۔** تصویر کے لیے وہی کال `image` کے ساتھ جاتی ہے۔

## 3. ثابت شدہ حقائق (کوڈ سے)

| حقیقت | جگہ |
|---|---|
| `OpenAi:ApiKey` ڈیفالٹ خالی ہے | `appsettings.json:52` |
| کلید خالی ہو تو `UnderstandAsync` فوراً `null` دیتا ہے | `OpenAiTurnInterpreter.cs` (`UnderstandAsync` کی پہلی سطر) |
| `null` پر ModelFirst `false` دیتا ہے، پھر `AnalyzeMessageAsync` بھی کلید نہ ہونے پر AI-unavailable دیتا ہے، آخر میں "samajh nahi aaya"/اختیارات | `ModelFirst.cs:39`, `OrderFlow.cs:91-104`, `OpenAiOrderAssistant.cs:56` |
| کلید خالی ہو تو وائس نوٹ ہر بار "not understood" | `OpenAiAudioTranscriber.cs:103` |
| ٹرن انٹرپریٹر کا پرامپٹ ٹیسٹ کی کئی لائنوں کی طرز پر پہلے سے لکھا ہے ("khareed abhi yaad nahi"، "kurta hai gents ka"، "total pandrah"، "Karachi wale bhai"، "DHA Phase Five") | `OpenAiTurnInterpreter.cs` Prompt |
| ایک خالی `OpenAi:ApiKey` کے ساتھ 40 کی 40 کھلی زبان کی لائنیں ایک جیسا ردعمل دیں گی | اوپر کا راستہ |
| 4,500 یونٹ ٹیسٹ پاس ہیں مگر وہ ماڈل کی جگہ mock/ٹرانسکرپٹ استعمال کرتے ہیں، اصل ماڈل پر نہیں؛ اصل ماڈل کے evals (`OTB_TURN_EVAL`, `OTB_VOICE_EVAL`) opt-in ہیں | `CLAUDE.md` |

نتیجہ: "سب فیل" کا پیٹرن (ایک بھی پاس نہیں، یعنی لائن 1 سے ہی) **کسی ایک منطقی بگ سے زیادہ بنیادی خرابی** کی طرف اشارہ کرتا ہے، کیونکہ کوڈ کا پرامپٹ انہی جملوں پر ٹیون ہے۔

## 4. ممکنہ وجوہات (اندازہ، ترجیح کے لحاظ سے) اور تصدیق

| # | وجہ | تصدیق (ایک منٹ) |
|---|---|---|
| A | جس سرور سے آپ نے ٹیسٹ کیا اس پر `OpenAi__ApiKey` خالی/غلط ہے (یا کوٹہ ختم / 401) | سرور لاگ: `ModelFirst Mode: action=…` کی سطر ہے؟ نہ ہو تو ماڈل کال ہی نہیں ہوئی۔ `Voice note transcription skipped: OpenAi:ApiKey is not set` والی سطر؟ |
| B | `Features:ModelFirst` تعیناتی میں "off" ہے (env/appsettings override) | لاگ میں `ModelFirst` کی سطریں بالکل غائب |
| C | آن بورڈنگ مکمل نہ ہونے سے state (مرحلہ 1) ہر پیغام نگل رہی ہے، اور `final` شرط (`OnboardingComplete && Idle`) غلط ہو جاتی ہے | `reset account` کے بعد `start` اور سیٹ اپ کے سارے سوالات مکمل کریں؛ پھر لائن 9 (`catalog`) |
| D | `UtcNow`/ڈیٹا بیس پرانا (dev DB) یا ایک ہی نمبر پر پرانی state | `reset account` بذریعہ `CommandKind.ResetAccount` |
| E | ماڈل نے سمجھا مگر انجن (`CanRunAsync`/`NeedsCustomerChoice`/Yes-No) نے سوال کر دیا، اور ٹیسٹر نے اسے "فیل" لکھ دیا | مارکنگ اصول: "A short question back is fine; answer it and judge the result" |
| F | ٹرانسکرپشن کی غلطی (صرف وائس پر) | echo "Maine suna" دیکھیں |

A/B سب سے ممکن ہیں کیونکہ وہ ہر لائن کو یکساں فیل کرتی ہیں۔ یہ **ابھی تصدیق شدہ نہیں**۔

## 5. بہتری (تصدیق کے بعد)
1. **فیل لاؤڈ:** کلید/ModelFirst نہ ہو تو شروع میں ایک واضح لاگ/`/health` فیلڈ ("AI not configured")۔ ابھی صرف خاموشی سے "samajh nahi aaya" آتا ہے، اس لیے ٹیسٹر اور مالک کو اصل وجہ نظر نہیں آتی۔
2. **Smoke test کے طور پر 5 لائنیں** (1, 10, 14, 22, 28) اصل ماڈل پر `TurnUnderstandingEval.Cases` میں شامل کریں اور تعیناتی سے پہلے `OTB_TURN_EVAL=1` چلائیں۔ CLAUDE.md کی ہدایت یہی ہے (keyword guard نہیں)۔
3. یونٹ ٹیسٹوں میں ایک ٹیسٹ جو بتائے کہ بغیر کلید 40 کیسز کتنے "unplaced" ہوتے ہیں، تاکہ یہ حالت بالکل صاف نظر آئے۔
4. لاگ میں `action=` اور `score` کے ساتھ ٹیسٹ شیٹ کا نمبر جوڑنے کے لیے ٹیسٹ موڈ۔

## 6. کسی دوسرے AI سے جانچ کے لیے
یہ فائلیں اور سوالات دیں:
- `ConversationEngine.cs` (HandleIdleCoreAsync)، `ConversationEngine.ModelFirst.cs` (TryModelFirstAsync)، `OpenAiTurnInterpreter.cs` (Prompt + UnderstandAsync)، `OpenAiOrderAssistant.cs:56`، `OpenAiAudioTranscriber.cs:103`، `appsettings.json` (`Features`, `OpenAi`)۔
- سوال: "اگر `OpenAi:ApiKey` خالی ہو تو کیا ہر کھلی زبان کا جملہ آخر میں clarification پر نہیں رکتا؟" اور "کیا اس کوڈ میں کوئی شرط ہے جو کلید ہونے پر بھی لائن 1 (add_product) کو روکے؟"

## 7. بازار کا فیصلہ
ایک بھی پاس نہ ہونے پر فروخت کا مشورہ نہیں۔ لیکن یہ بھی واضح ہے کہ ابھی **وجہ A/B/C میں سے کون سی ہے** معلوم نہیں؛ ممکن ہے کوڈ کی سمجھ ٹھیک ہو اور خرابی صرف تعیناتی کی ہو۔ فیصلہ تب ہو جب کلید/ModelFirst ٹھیک کر کے 40 لائنیں دوبارہ چلائی جائیں اور ہدف (28, 29, 33, 34 سب سیف، کل ≥ 34/40) دیکھا جائے۔
