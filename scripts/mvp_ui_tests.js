// Drives the chat page (scripts/mvp_chat_sim.html) in a real phone-size browser the way sellers use WhatsApp: real clicks, typing, lists.
//   python3 scripts/mvp_e2e.py --out /tmp/ui --serve   then   node scripts/mvp_ui_tests.js http://127.0.0.1:9850 /tmp/ui/shots
const { chromium } = require('playwright'); const fs = require('fs');
const [base, shots] = process.argv.slice(2); fs.mkdirSync(shots, { recursive: true });
const results = [], sleep = ms => new Promise(r => setTimeout(r, ms)), seed = Date.now() % 1000000;
class Phone {
  constructor(page, phone, name) { Object.assign(this, { page, phone, name }); }
  state() { return fetch(`${base}/ui/state?phone=${this.phone}`).then(r => r.json()); }
  async settle(before) { // a reply came (or 1.5 s passed in silence) and the bot has nothing left to do
    const t0 = Date.now(); for (;;) { const busy = (await this.state()).busy, n = await this.page.locator('.in').count();
      if (!busy && (n > before || Date.now() - t0 > 1500)) break; if (Date.now() - t0 > 60000) throw Error('no answer in 60 s'); await sleep(150); }
    await sleep(350); this.said = (await this.page.locator('.in').allInnerTexts()).slice(before).join(' || '); return this.said; }
  async act(f) { const n = await this.page.locator('.in').count(); await f(); return this.settle(n); }
  type(text) { return this.act(async () => { await this.page.fill('#t', text); await this.page.click('#send'); }); }
  btn(label) { return this.page.locator('.opt:not(.list)', { hasText: label }).last(); }
  tap(label) { return this.act(() => this.btn(label).click({ timeout: 4000 })); }
  async pick(label) { return this.act(async () => { await this.page.locator('.opt.list').last().click(); await this.page.locator('#sheet .row', { hasText: label }).click({ timeout: 4000 }); await this.page.click('#sheetSend'); }); }
  shot(n) { return this.page.screenshot({ path: `${shots}/${n}.png` }); }
  async check(id, title, expect, f) { let ok = false, why = ''; try { ok = !!(await f()); } catch (e) { why = String(e.message).split('\n')[0]; }
    if (!ok) await this.shot(id); results.push({ id, shop: 'U ' + this.name, title, expect, status: ok ? 'PASS' : 'FAIL', why, trace: [String(this.said || '')] }); }
  async setup(lang, start, shop, kind, mode) { await this.type('hi'); await this.tap(lang); await this.tap(start); await this.type(shop); await this.type('skip'); await this.pick(kind); return this.tap(mode); }
  async clipped() { return this.page.locator('.opt').evaluateAll(l => l.filter(e => e.scrollWidth > e.clientWidth + 1).map(e => e.innerText)); }
}
const order = (who, n) => `${who}, 1 lawn suit, 0312${n}, Gulberg Lahore`;
async function roman(p) {
  await p.check('U01', 'Whole setup by taps and the list sheet', 'Setup complete', async () => { await p.setup('Roman Urdu', 'Setup karein', 'Ayesha Boutique', 'Kapray', 'delivery'); await p.shot('setup-done'); return (await p.state()).seller.OnboardingComplete; });
  await p.check('U02', 'Add a product, tap Save', 'Saved', async () => { await p.type('Lawn Suit - 3500, cost 2500, stock 20'); await p.tap('Save'); return (await p.state()).products.length === 1; });
  await p.check('U03', 'Save double-clicked', 'One order, stock 19', async () => { await p.type(order('Aliya', '1111111')); await p.shot('slip'); await p.act(() => p.btn('Save').dblclick()); await sleep(800); const s = await p.state(); return s.orders.length === 1 && s.products[0].StockQty === 19; });
  await p.check('U04', 'Save and Cancel tapped together', 'Saved once or not at all, stock agrees', async () => { await p.type(order('Beena', '2222222')); await p.act(async () => { const c = p.btn('Cancel'), s = p.btn('Save'); await s.click(); await c.click(); }); await sleep(1500); const s = await p.state(), n = s.orders.filter(o => o.CName === 'Beena' && o.Status !== 3).length; return n <= 1 && s.products[0].StockQty === 19 - n; });
  await p.type('cancel');
  await p.check('U05', 'Cancel tapped, then "yes" typed', 'The order is dropped, as the bot asked', async () => { const n = (await p.state()).orders.length; await p.type(order('Celina', '3333333')); await p.tap('Cancel'); await p.type('yes'); await p.shot('cancel-then-yes'); return (await p.state()).orders.length === n; });
  await p.check('U06', 'Cancel tapped, then its own button', 'The order is dropped', async () => { const n = (await p.state()).orders.length; await p.type(order('Dua', '4444444')); await p.tap('Cancel'); await p.tap('Haan, cancel'); return (await p.state()).orders.length === n; });
  await p.check('U07', 'Scrolls up and taps an old Save', 'Nothing saved, the bot says why', async () => { const n = (await p.state()).orders.length; await p.act(() => p.page.locator('.opt', { hasText: 'Save' }).first().click()); return (await p.state()).orders.length === n && p.said; });
  await p.check('U08', 'Edit button on the slip', 'Asks what to change, then the slip shows the new address', async () => { await p.type(order('Erum', '5555555')); await p.tap('Edit'); await p.shot('edit'); await p.type('address Township Lahore'); return p.said.includes('Township'); });
  await p.type('cancel'); await p.type('haan cancel karein');
  await p.check('U09', 'Menu list, every page opens', 'Orders, Reports, Catalog, Customers, Settings all open', async () => { for (const r of ['Orders', 'Reports', 'Catalog', 'Customers', 'Settings']) { await p.type('menu'); if (r === 'Orders') await p.shot('menu'); await p.pick(r); if (!p.said || /available nahi|active nahi/.test(p.said)) throw Error(r + ': ' + p.said.slice(0, 80)); } return true; });
  await p.check('U10', 'Order made only by taps', 'Reaches a product to pick', async () => { await p.type('naya order'); await p.shot('tap-order'); return p.said && await p.page.locator('.opt').count(); });
  await p.type('cancel');
  await p.check('U11', 'No button text is cut on a phone', 'Every label fits', async () => { const c = await p.clipped(); if (c.length) throw Error(c.join(', ')); return true; });
}
async function lang(p, id, tapLang, start, shop, kind, mode, lines, save, orderText, name) {
  await p.check(id + '1', 'Setup by taps', 'Complete', async () => { await p.setup(tapLang, start, shop, kind, mode); await p.shot(name + '-setup'); return (await p.state()).seller.OnboardingComplete; });
  await p.check(id + '2', 'Product and order by taps', 'Order saved', async () => { await p.type(lines); await p.tap(save); await p.type(orderText); await p.shot(name + '-slip'); await p.tap(save); return (await p.state()).orders.length === 1; });
  await p.check(id + '3', 'Expense, account, menu look right', 'Answers', async () => { await p.type('expense 500 chai'); await p.type(name === 'urdu' ? 'آج کا حساب' : "today's summary"); await p.shot(name + '-account'); const rom = /munafa|kharcha|tankhwah|asal bachat/i.test(p.said); if (rom) throw Error('Roman Urdu inside: ' + p.said.match(/.*(munafa|asal bachat).*/i)[0]); await p.type('menu'); await p.shot(name + '-menu'); return true; });
  await p.check(id + '4', 'No button text is cut on a phone', 'Every label fits', async () => { const c = await p.clipped(); if (c.length) throw Error(c.join(', ')); return true; });
}
(async () => {
  const b = await chromium.launch(), t0 = Date.now();
  const open = async (n, name) => { const c = await b.newContext({ viewport: { width: 390, height: 800 }, deviceScaleFactor: 1, isMobile: true, hasTouch: true }); const page = await c.newPage(), phone = `9234${String(seed).padStart(6, '0')}${n}0`; await page.goto(`${base}/ui?phone=${phone}`); return new Phone(page, phone, name); };
  await Promise.all([open(1, 'Roman Urdu').then(roman),
    open(2, 'English').then(p => lang(p, 'U2', 'English', 'Start Setup', 'Karachi Bakes', 'Food', 'delivery', 'Brownie - 250, stock 60', 'Save', 'Omar, 2 brownie, 03028887776, Korangi', 'english')),
    open(3, 'Urdu').then(p => lang(p, 'U3', 'اردو', 'سیٹ اپ', 'علی موبائلز', 'الیکٹرانکس', 'ڈیلیوری', 'Samsung A15 - 52000, stock 5', 'محفوظ', 'عمران، 1 Samsung A15، 03125556667، صدر راولپنڈی', 'urdu'))]);
  await b.close(); results.sort((a, c) => a.id < c.id ? -1 : 1); fs.writeFileSync(`${shots}/results.json`, JSON.stringify({ results }, null, 1));
  const bad = results.filter(r => r.status === 'FAIL'); console.log(`${results.length - bad.length} passed, ${bad.length} failed in ${Math.round((Date.now() - t0) / 1000)}s`); bad.forEach(r => console.log(' ', r.id, r.title, '|', r.why, '|', r.trace[0].replace(/\n/g, ' / ').slice(0, 200))); process.exit(bad.length ? 1 : 0);
})();
