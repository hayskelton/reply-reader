// Only disposable hosted Windows gets a visible synthetic browser. The reader
// gets no DOM connection. Ranges from the browser serve as independent truth.
const { chromium } = require('playwright');
const fs = require('node:fs');
const path = require('node:path');
const { spawn } = require('node:child_process');
const { GITHUB_ACTIONS, RUNNER_ENVIRONMENT, RUNNER_OS } = process.env;
if (GITHUB_ACTIONS !== 'true' || RUNNER_ENVIRONMENT !== 'github-hosted' || RUNNER_OS !== 'Windows')
  throw new Error('Hosted Windows required.');
const [driver, exe, scratch] = process.argv.slice(2);
const text = 'A gentle breeze moved through the orchard while the morning team checked the first delivery. ' +
  'The yellow truck reached the gate before lunch. The driver opened the door and carried three wooden crates inside. ' +
  'Then everyone returned to the garden to finish the work before the afternoon rain.';
// Start/end samples at 24 kHz from a local Hazel reading of the four synthetic
// sentences above. No audio, account, private reply, or model is needed on CI.
const timings = [
  [1211,3029],[4543,13023],[14538,21201],[22715,29378],[30893,35133],[36041,39070],
  [39676,50579],[51488,56334],[57545,58757],[59362,66934],[68448,73900],[75414,81775],
  [82380,84198],[85409,91164],[92375,104793],[114262,117896],[119108,126073],[127285,132737],
  [133948,140914],[142731,144246],[145760,150303],[151212,161509],[163024,174230],[183699,186122],
  [187636,197025],[198237,205203],[206414,208231],[208837,217620],[219135,223375],[224889,233067],
  [234581,239730],[240941,247302],[248210,254268],[255176,267594],[280395,287664],[288875,300990],
  [301596,311287],[312196,314013],[314922,316436],[317042,326128],[327340,329460],[330368,338546],
  [339757,341574],[342786,349752],[350963,360352],[361564,365198],[366107,377616],[378524,385187]
];

function checkScroll(boxes, offsets, trace) {
  // Separate the intentional opening jump from subsequent forward following.
  const start = offsets.filter(([at]) => at <= trace[0][0]).at(-1);
  if (!start || start[1] < 280 || start[1] > 324)
    throw new Error('Did not reveal the chosen reply at playback start: ' + JSON.stringify(offsets));
  console.log('Opening moved from', offsets[0][1], 'to', start[1], 'with reply at 320');
  offsets = offsets.slice(offsets.indexOf(start));
  const first = new Map();
  let total = 0, hits = 0, empty = 0, longest = 0, gapStart, pos = 0;
  for (const [wall, at, drawn, x, y, w, h] of trace) {
    while (pos + 1 < offsets.length && offsets[pos + 1][0] <= wall) pos++;
    const index = timings.findIndex(([start, end]) => start <= 48 * at && end > 48 * at);
    if (index < 0) { gapStart = undefined; continue; }
    const [left, top, width, height] = boxes[index];
    const cx = left + width / 2, cy = top + height / 2 - offsets[pos][1];
    total++;
    if (w > 0 && cx >= x && cx < x + w && cy >= y && cy < y + h) {
      hits++;
      if (!first.has(index)) first.set(index, drawn - timings[index][0] / 48);
      gapStart = undefined;
    } else {
      if (!w) empty++;
      gapStart ??= at;
      longest = Math.max(longest, drawn - gapStart);
    }
  }
  const delays = Array.from(first.values()).sort((a,b) => a-b);
  const p95 = delays[Math.ceil(delays.length * .95) - 1] ?? Infinity;
  const moves = offsets.slice(1).map(([,y],i) => y - offsets[i][1]);
  const jumps = moves.filter(delta => delta < 0).length;
  const lost = timings.map((_,i) => i).filter(i => !first.has(i));
  console.log('Hazel 2x scroll fixture', {hits,total,empty,words:first.size,lost,
    delayP95:Math.round(p95), longest, offsets:offsets.map(x => x[1]), jumps});
  if (boxes.length !== timings.length || moves.length < 2 || jumps || total < timings.length ||
      hits < total * .95 || first.size < timings.length * .95 || p95 > 50 || longest > 150)
    throw new Error('Hosted follow-along lost the speaking row during scrolling.');
}

async function run(page, scrolling, paragraph = false) {
  const displayed = await page.locator('article').textContent();
  const boxes = await page.locator('article').evaluate(article => {
    const node = article.firstChild;
    return [...node.nodeValue.matchAll(/[a-z]+/ig)].filter(token => token[0] !== 'Preview').map(token => {
      const range = document.createRange();
      range.setStart(node, token.index);
      range.setEnd(node, token.index + token[0].length);
      const box = range.getBoundingClientRect();
      return [box.x, box.y, box.width, box.height].map(Math.round);
    });
  });
  if (scrolling) {
    const initial = await page.locator('[aria-label="Conversation"]').evaluate(el => el.scrollTop);
    for (const box of boxes) box[1] += initial;
  }
  fs.writeFileSync(path.join(scratch, 'tracking.json'), JSON.stringify({
    text: paragraph ? displayed : text, displayed, boxes, paragraph, timings:scrolling ? timings : null
  }));
  await new Promise((resolve,reject) => {
    const child = spawn(driver,[exe, scratch],{stdio:'inherit', windowsHide:true, timeout:55000});
    child.on('error', reject);
    child.on('exit', code => code === 0 ? resolve() : reject(new Error('Hosted tracker failed: ' + code)));
  });
  if (scrolling) checkScroll(boxes, await page.evaluate(() => window.offsets),
    JSON.parse(fs.readFileSync(path.join(scratch,'trace.json'), 'utf8')));
}

(async () => {
  const browser = await chromium.launch({headless: false, args: [
    '--force-renderer-accessibility', '--window-size=940,675', '--window-position=0,0', '--force-device-scale-factor=1'
  ]});
  try {
    const page = await browser.newPage({viewport: null});
    if (process.argv.includes('--paragraph')) {
      await page.setContent('<title>Reply tracking fixture</title>' +
        '<style>article{margin:80px;width:520px;white-space:pre-wrap;font:20px/1.55 "Segoe UI"}</style>' +
        '<article>Leave the opening paragraph alone.\n\nStart here and continue to the end.\n\nKeep this final paragraph.</article>');
      await page.bringToFront();
      await run(page, false, true);
      if (await page.evaluate(() => window.scrollY || String(window.getSelection()).length))
        throw new Error('Paragraph Play moved or selected the document.');
      return;
    }
    await page.setContent('<title>Reply tracking fixture</title><style>body{padding:20px;margin:0;color:black;background:white;font:20px/1.55 "Segoe UI"}article{width:640px}aside{color:red}</style>' +
      '<aside>Unrelated line outside the reply</aside><article>' + text + '</article><aside>Footer outside the reply</aside>');
    await page.bringToFront();
    await run(page, false);
    // Extra visible label inside the spoken sentence, as with a link preview.
    // The expected positions come from the rendered nodes, not the speech script.
    await page.locator('article').evaluate(a => { a.textContent = a.textContent.replace('gentle', 'gentle Preview'); });
    await run(page, false);
    await page.locator('article').evaluate((a, original) => { a.textContent = original; }, text);
    await page.evaluate(() => {
      const article = document.querySelector('article');
      article.style.width = '406px';
      const region = document.createElement('div');
      region.setAttribute('role','group');
      region.setAttribute('aria-label','Conversation');
      region.tabIndex = 0;
      region.style.cssText = 'height:164px;width:450px;overflow:auto;overflow-anchor:none';
      article.replaceWith(region);
      const prior = document.createElement('div');
      prior.style.height = '320px';
      prior.textContent = 'Earlier reply that must stay above the chosen answer.';
      region.append(prior, article);
      region.scrollTop = region.scrollHeight;
      if (region.scrollTop <= 320) throw new Error('Opening fixture did not start below the first line.');
      window.offsets = [[Date.now(), region.scrollTop]];
      region.addEventListener('scroll', () => window.offsets.push([Date.now(), region.scrollTop]));
    });
    await run(page, true);
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode=1; });
