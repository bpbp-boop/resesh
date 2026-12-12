const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");

const websiteDir = path.join(__dirname, "..", "website");

function listHtmlFiles(dir) {
  const results = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      results.push(...listHtmlFiles(full));
    } else if (entry.name.endsWith(".html")) {
      results.push(full);
    }
  }
  return results;
}

function expectedCanonicalUrl(file) {
  const rel = path.relative(websiteDir, file).replace(/\\/g, "/");
  if (rel === "index.html") {
    return "https://resesh.net/";
  }
  return `https://resesh.net/${rel.replace(/\.html$/, "")}`;
}

test("sitemap.xml matches the extensionless canonical URL of every website page", () => {
  const htmlFiles = listHtmlFiles(websiteDir);
  assert.ok(htmlFiles.length > 0, "expected HTML pages in website/");

  const canonicalUrls = htmlFiles.map(file => {
    const html = fs.readFileSync(file, "utf8");
    const rel = path.relative(websiteDir, file).replace(/\\/g, "/");
    const expected = expectedCanonicalUrl(file);

    const canonical = html.match(/<link\s+rel="canonical"\s+href="([^"]+)"\s*>/);
    assert.ok(canonical, `${rel} is missing a canonical link`);
    assert.equal(canonical[1], expected, `${rel} canonical URL should match Cloudflare extensionless URL`);

    const ogUrl = html.match(/<meta\s+property="og:url"\s+content="([^"]+)"\s*>/);
    if (ogUrl) {
      assert.equal(ogUrl[1], expected, `${rel} og:url should match canonical URL`);
    }

    return canonical[1];
  });

  const sitemap = fs.readFileSync(path.join(websiteDir, "sitemap.xml"), "utf8");
  const sitemapUrls = [...sitemap.matchAll(/<loc>([^<]+)<\/loc>/g)].map(match => match[1]);

  assert.equal(new Set(sitemapUrls).size, sitemapUrls.length, "sitemap.xml has duplicate <loc> entries");
  assert.deepEqual([...sitemapUrls].sort(), [...canonicalUrls].sort());
});

test("feed.xml links use extensionless canonical URLs", () => {
  const feed = fs.readFileSync(path.join(websiteDir, "feed.xml"), "utf8");
  assert.doesNotMatch(feed, /https:\/\/resesh\.net\/[^"<\s]+\.html\b/);
});

test("robots.txt allows crawling and advertises sitemap.xml", () => {
  const robots = fs.readFileSync(path.join(websiteDir, "robots.txt"), "utf8");
  assert.match(robots, /^User-agent:\s*\*\s*$/m);
  assert.match(robots, /^Allow:\s*\/\s*$/m);
  assert.match(robots, /^Sitemap:\s*https:\/\/resesh\.net\/sitemap\.xml\s*$/m);
});
