// Run in a disposable production checkout before packaging. Only public IDs enter files.
const fs = require('node:fs');
const base = 'https://analytics.oleksandr-vinichenko.com';
async function request(path, data) {
  const response = await fetch(base + '/api/' + path, {
    method: data ? 'POST' : 'GET', redirect: 'error', signal: AbortSignal.timeout(15000),
    headers: { Authorization: 'Bearer ' + process.env.UMAMI_TOKEN, 'Content-Type': 'application/json' },
    body: data && JSON.stringify(data)
  });
  if (!response.ok) throw Error('Umami HTTP ' + response.status);
  return response.json();
}
async function resolve(domain) {
  const matches = [];
  for (let page = 1; ; page++) {
    const { data, count, pageSize } = await request('websites?includeTeams=true&search=' + domain + '&page=' + page);
    if (!Array.isArray(data) || !(pageSize > 0) || !(count >= 0)) throw Error('Invalid website list');
    matches.push(...data.filter(w => w.domain?.toLowerCase() === domain));
    if (page * pageSize >= count) break;
    if (!data.length) throw Error('Incomplete website list');
  }
  if (matches.length > 1) throw Error('Duplicate Umami domain ' + domain);
  const { id } = matches[0] || await request('websites', { name: domain, domain });
  if (!/^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(id)) throw Error('Invalid site ID');
  return id;
}
async function main([domain, ...files]) {
  if (!process.env.UMAMI_TOKEN) {
    console.warn('UMAMI_TOKEN unset. Skipping automatic registration.');
    return;
  }
  if (!/^(?:[a-z0-9-]+\.)+[a-z]{2,}$/.test(domain || '') || /(^|\.)preview[.-]/.test(domain))
    throw Error('Expected production hostname');
  const originals = files.map(file => [file, fs.readFileSync(file, 'utf8')]);
  const id = await resolve(domain);
  if (!files.length) return console.log(id);
  const tag = '<script defer src="' + base + '/script.js" data-website-id="' + id + '" data-domains="' + domain + '" data-do-not-track="true" data-exclude-search="true" data-exclude-hash="true" data-performance="true"></script><script defer src="/analytics-events.js"></script>';
  for (const [file, source] of originals) {
    if (source.includes(tag)) continue;
    if (source.includes('data-website-id')) throw Error('Existing tracker in ' + file);
    const end = file.endsWith('.html') ? '</head>' : '</body>';
    if (!source.includes(end)) throw Error('No ' + end + ' in ' + file);
    fs.writeFileSync(file, source.replace(end, tag + '\n' + end));
  }
}
main(process.argv.slice(2)).catch(error => { console.error(error.message); process.exitCode = 1; });
