# Pilot monitoring (run once a day)

Sqlite queries (what `docker-compose.yml` runs). Read-only. "Today" is Pakistan time (timestamps are stored in UTC, hence `+5 hours`).
For yesterday, replace `date('now','+5 hours')` with `date('now','+5 hours','-1 day')`.

Open the database on the server (needs `sqlite3`; with docker the file is `ordertrackerbot.db` inside the `order-tracker-db-data` volume):

```bash
sqlite3 -readonly -box /path/to/ordertrackerbot.db
```

## 1. Orders per seller today

A seller with 0 is as important as a failure: call them.

```sql
SELECT s.Id, COALESCE(s.BusinessName, s.WhatsAppPhoneNumber) AS seller, COUNT(o.Id) AS orders_today
FROM Sellers s
LEFT JOIN Orders o ON o.SellerId = s.Id AND date(o.CreatedAt, '+5 hours') = date('now', '+5 hours')
GROUP BY s.Id
ORDER BY orders_today DESC;
```

## 2. Friction today: what the seller typed, and what the bot answered

Each "did not understand / which one?" reply, with the seller message just before it. Read every row.

```sql
SELECT time(o.CreatedAt, '+5 hours') AS pkt, o.Phone,
  (SELECT i.RawText FROM MessageLogs i
   WHERE i.Phone = o.Phone AND i.Direction = 'inbound' AND i.Id < o.Id
   ORDER BY i.Id DESC LIMIT 1) AS seller_said,
  substr(o.RawText, 1, 120) AS bot_replied
FROM MessageLogs o
WHERE o.Direction = 'outbound'
  AND date(o.CreatedAt, '+5 hours') = date('now', '+5 hours')
  AND (o.RawText LIKE '%samajh nahi%'
    OR o.RawText LIKE '%wazeh nahi ho%'
    OR o.RawText LIKE '%kaam abhi main nahi karta%'
    OR o.RawText LIKE '%سمجھ نہیں%'
    OR o.RawText LIKE '%واضح نہیں ہو%'
    OR o.RawText LIKE '%کام ابھی میں نہیں کرتا%'
    OR o.RawText LIKE '%not understand%'
    OR o.RawText LIKE '%not fully understand%'
    OR o.RawText LIKE '%not sure what you want%'
    OR o.RawText LIKE '%cannot do that yet%'
    OR o.RawText LIKE '%not getting this right%')
ORDER BY o.Id;
```

`mf_ask` counts (`RouterDecisions` has no seller and no message text, so it gives volume only; use the query above to see who and what):

```sql
SELECT IntentId, Outcome, COUNT(*) AS n
FROM RouterDecisions
WHERE date(CreatedAt, '+5 hours') = date('now', '+5 hours')
  AND Outcome IN ('mf_ask', 'mf_decline', 'mf_moved', 'guess', 'guess_no', 'ignored')
GROUP BY IntentId, Outcome
ORDER BY n DESC;
```

## 3. First-message order success rate (%)

The app does not store this directly, so this is a proxy. An order counts as first-try when:
the bot sent no "did not understand / which one?" reply to that seller in the 10 minutes before the order was saved,
**and** the order was not edited or cancelled within an hour.

```sql
WITH today AS (
  SELECT o.Id, o.CreatedAt, o.CorrectedWithinHour, s.WhatsAppPhoneNumber AS phone
  FROM Orders o JOIN Sellers s ON s.Id = o.SellerId
  WHERE date(o.CreatedAt, '+5 hours') = date('now', '+5 hours')
), scored AS (
  SELECT t.Id,
    t.CorrectedWithinHour = 0 AND NOT EXISTS (
      SELECT 1 FROM MessageLogs m
      WHERE m.Phone = t.phone AND m.Direction = 'outbound'
        AND julianday(m.CreatedAt) BETWEEN julianday(t.CreatedAt) - 10.0 / 1440 AND julianday(t.CreatedAt)
        AND (m.RawText LIKE '%samajh nahi%'
          OR m.RawText LIKE '%wazeh nahi ho%'
          OR m.RawText LIKE '%kaam abhi main nahi karta%'
          OR m.RawText LIKE '%سمجھ نہیں%'
          OR m.RawText LIKE '%واضح نہیں ہو%'
          OR m.RawText LIKE '%کام ابھی میں نہیں کرتا%'
          OR m.RawText LIKE '%not understand%'
          OR m.RawText LIKE '%not fully understand%'
          OR m.RawText LIKE '%not sure what you want%'
          OR m.RawText LIKE '%cannot do that yet%'
          OR m.RawText LIKE '%not getting this right%')
    ) AS first_try
  FROM today t
)
SELECT COUNT(*) AS orders,
       COALESCE(SUM(first_try), 0) AS first_try,
       ROUND(100.0 * SUM(first_try) / NULLIF(COUNT(*), 0), 1) AS success_pct
FROM scored;
```

Reading it:
- Orders the seller gave up on are never saved, so they are **not** in this %. A high % with a long list in query 2 is a bad day.
- A missing-field question ("phone number?") does not count as a failure.
- With few orders a day, judge the 14-day total, not one day.

## Daily routine (5 minutes)

1. Query 1: anyone at 0? Message them.
2. Query 2: copy each real failure into a sheet: date, seller, what they typed.
3. Query 3: note the %.
4. Same failure 3+ times → fix it. Fewer → leave it (feature freeze).

`MessageLogs` holds sellers' raw messages with customer names and phone numbers. Do not paste the output into public chats or issues.
