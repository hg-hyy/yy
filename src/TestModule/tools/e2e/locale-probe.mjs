import { Cdp, httpJson, sleep } from "./cdp.mjs";

async function probe(port, label) {
  const list = await httpJson(`http://127.0.0.1:${port}/json/list`);
  const page = list.find(t => t.type === "page");
  const cdp = await Cdp.connectBrowser(page.webSocketDebuggerUrl);
  await cdp.send("Page.enable");
  await cdp.send("Page.navigate", { url: "https://192.168.18.136/login" });
  await sleep(3500);
  const j = await cdp.ev(`JSON.stringify({
    lang: navigator.language,
    langs: navigator.languages,
    intl: Intl.DateTimeFormat().resolvedOptions().locale,
    tz: Intl.DateTimeFormat().resolvedOptions().timeZone,
    ua: navigator.userAgent.slice(0, 90),
    placeholders: [...document.querySelectorAll('input')].map(i => i.placeholder).filter(Boolean)
  })`);
  console.log(`\n=== ${label} (port ${port}) ===`);
  console.log(j);
  cdp.close();
}

await probe(9222, "moli 1.1.26");
await probe(9223, "Chromium 156");
