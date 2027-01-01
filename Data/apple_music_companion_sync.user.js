// ==UserScript==
// @name         Sleeve Note - RYM, AOTY & ChartMasters Sync
// @namespace    http://127.0.0.1:47832/
// @version      1.3.6
// @description  浏览 RateYourMusic / AlbumOfTheYear / ChartMasters 页面时，自动把已渲染的真实评分、年终榜与 CSPC 全球销量静默同步给本地 Sleeve Note。
// @match        https://rateyourmusic.com/release/*
// @match        https://rateyourmusic.com/charts/*
// @match        https://www.albumoftheyear.org/album/*
// @match        https://albumoftheyear.org/album/*
// @match        https://www.albumoftheyear.org/ratings/*
// @match        https://albumoftheyear.org/ratings/*
// @match        https://www.albumoftheyear.org/list/summary/*
// @match        https://albumoftheyear.org/list/summary/*
// @match        https://chartmasters.org/*
// @match        https://www.chartmasters.org/*
// @grant        GM_xmlhttpRequest
// @grant        GM_registerMenuCommand
// @connect      127.0.0.1
// @run-at       document-idle
// ==/UserScript==

(function () {
  'use strict';

  const PORTS = [47832, 47833, 47834, 47835, 47836];

  function gmRequest(opts) {
    return new Promise((resolve, reject) => {
      GM_xmlhttpRequest({
        ...opts,
        timeout: opts.timeout || 2200,
        onload: (res) => resolve(res),
        onerror: (err) => reject(err),
        ontimeout: () => reject(new Error('timeout'))
      });
    });
  }

  async function findCompanionPort() {
    for (const port of PORTS) {
      try {
        const res = await gmRequest({
          method: 'GET',
          url: `http://127.0.0.1:${port}/health`,
          timeout: 800
        });
        if (res.status === 200 && res.responseText && (res.responseText.includes('SleeveNote') || res.responseText.includes('AppleMusicCompanion') || res.responseText.includes('MusicCompanion'))) {
          return port;
        }
      } catch (_) {
        // try next port
      }
    }
    return null;
  }

  function showSyncedBadge(text) {
    try {
      const old = document.getElementById('amc-sync-toast');
      if (old) old.remove();

      const el = document.createElement('div');
      el.id = 'amc-sync-toast';
      el.textContent = text;
      el.style.cssText = [
        'position:fixed',
        'right:18px',
        'bottom:18px',
        'z-index:2147483647',
        'background:rgba(28,28,30,0.92)',
        'color:#ffffff',
        'font:500 12.5px/1.4 -apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif',
        'padding:9px 14px',
        'border-radius:999px',
        'box-shadow:0 8px 24px rgba(0,0,0,0.34)',
        'backdrop-filter:blur(16px)',
        'transition:opacity 0.35s ease',
        'pointer-events:none'
      ].join(';');
      document.body.appendChild(el);
      setTimeout(() => { el.style.opacity = '0'; }, 3100);
      setTimeout(() => { el.remove(); }, 3500);
    } catch (_) {}
  }

  function preferredLocaleText(el) {
    if (!el) return '';
    const orig = el.querySelector('.ui_name_locale_original');
    if (orig && orig.textContent.trim()) return orig.textContent.trim();
    const clone = el.cloneNode(true);
    clone.querySelectorAll('.ui_name_locale_language').forEach(n => n.remove());
    return (clone.textContent || '').replace(/\s+/g, ' ').trim();
  }

  function splitArtistAlbum(raw) {
    const cleaned = (raw || '').replace(/\s*\|\s*.*$/, '').replace(/\s+/g, ' ').trim();
    const seps = [' - ', ' – ', ' — '];
    for (const sep of seps) {
      const idx = cleaned.indexOf(sep);
      if (idx > 0 && idx + sep.length < cleaned.length) {
        return {
          artist: cleaned.slice(0, idx).trim(),
          album: cleaned.slice(idx + sep.length).trim()
        };
      }
    }
    return null;
  }

  function extractRymAlbumPage() {
    const titleEl = document.querySelector('.album_title');
    const artistEls = document.querySelectorAll('.album_info .artist, a.artist[itemprop="byArtist"]');
    const avgEl = document.querySelector('.avg_rating');
    if (!titleEl || !avgEl) return null;

    const album = preferredLocaleText(titleEl);
    const artists = Array.from(artistEls)
      .map(el => preferredLocaleText(el))
      .filter(Boolean);
    const artist = [...new Set(artists)].slice(0, 2).join(' & ');
    const rym = parseFloat((avgEl.textContent || '').trim());
    if (!album || !artist || Number.isNaN(rym) || rym < 0.5 || rym > 5.0) return null;

    let rymRank = null;
    const rankMatch = (document.body.innerText || '').match(/#(\d{1,5})\s+overall/i);
    if (rankMatch) {
      const r = parseInt(rankMatch[1], 10);
      if (r >= 1 && r <= 5000) rymRank = r;
    }

    return { source: 'rym_album', items: [{ artist, album, rym: Math.round(rym * 100) / 100, rymRank }] };
  }

  function extractRymChartsPage() {
    const rows = document.querySelectorAll('.page_charts_section_charts_item_wrapper, .page_charts_section_charts_item');
    const seen = new Set();
    const items = [];

    rows.forEach((row, idx) => {
      const titleLink = row.querySelector('.page_charts_section_charts_item_link, .page_charts_section_charts_item_title a');
      const primaryWrap = row.querySelector('.page_charts_section_charts_item_credited_links_primary');
      const avgEl = row.querySelector('.page_charts_section_charts_item_details_average_num');
      if (!titleLink || !primaryWrap || !avgEl) return;

      const album = preferredLocaleText(titleLink);
      const artistLinks = primaryWrap.querySelectorAll('a.artist');
      const artist = artistLinks.length > 0
        ? Array.from(artistLinks).map(preferredLocaleText).filter(Boolean).join(' & ')
        : preferredLocaleText(primaryWrap);
      const rym = parseFloat((avgEl.textContent || '').trim());
      if (!album || !artist || Number.isNaN(rym) || rym < 0.5 || rym > 5.0) return;

      const key = `${artist.toLowerCase()}::${album.toLowerCase()}`;
      if (seen.has(key)) return;
      seen.add(key);

      let rymRank = null;
      const idMatch = (row.id || '').match(/^pos(\d{1,5})$/i);
      if (idMatch) {
        rymRank = parseInt(idMatch[1], 10);
      } else {
        const topLine = row.querySelector('.page_charts_section_charts_item_top_line');
        const rm = topLine ? (topLine.textContent || '').match(/\b#?(\d{1,5})\b/) : null;
        if (rm) rymRank = parseInt(rm[1], 10);
        else rymRank = idx + 1;
      }

      items.push({ artist, album, rym: Math.round(rym * 100) / 100, rymRank });
    });

    return items.length > 0 ? { source: 'rym_chart', items } : null;
  }

  function parseCompactCount(rawNum, suffix) {
    if (!rawNum) return null;
    const n = parseFloat(String(rawNum).replace(/,/g, ''));
    if (Number.isNaN(n) || n <= 0) return null;
    const s = (suffix || '').toLowerCase();
    if (s === 'm') return Math.round(n * 1000000);
    if (s === 'k') return Math.round(n * 1000);
    return Math.round(n);
  }

  function extractAotyAlbumPage() {
    const artistEl = document.querySelector('.artist a, .artist');
    const albumEl = document.querySelector('.albumTitle span[itemprop="name"], .albumTitle');
    const scoreEl = document.querySelector('.albumUserScore a, .albumUserScore');
    if (!artistEl || !albumEl || !scoreEl) return null;

    const artist = (artistEl.textContent || '').replace(/\s+/g, ' ').trim();
    const album = (albumEl.textContent || '').replace(/\s+/g, ' ').trim();
    const aoty = parseInt((scoreEl.textContent || '').trim(), 10);
    if (!artist || !album || Number.isNaN(aoty) || aoty < 1 || aoty > 100) return null;

    let aotyCount = null;
    const box = document.querySelector('.albumUserScoreBox');
    if (box) {
      const m = (box.textContent || '').match(/([\d,.]+)\s*([kKmM])?\s+ratings?/i)
        || (box.textContent || '').match(/\(\s*([\d,.]+)\s*([kKmM])?\s*\)/);
      if (m) {
        aotyCount = parseCompactCount(m[1], m[2]);
      }
    }

    return { source: 'aoty_album', items: [{ artist, album, aoty, aotyCount }] };
  }

  function cleanText(raw) {
    return (raw || '').replace(/\s+/g, ' ').trim();
  }

  function getFullNodeText(el) {
    if (!el) return '';
    try {
      const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
      const parts = [];
      let node;
      while ((node = walker.nextNode())) {
        const t = (node.nodeValue || '').trim();
        if (t) parts.push(t);
      }
      return parts.join(' ');
    } catch (_) {
      return cleanText(el.textContent || '');
    }
  }

  function extractAlbumIdFromHref(href) {
    if (!href) return null;
    try {
      const u = new URL(href, location.origin);
      const mId = u.pathname.match(/\/album\/(\d+)\b/i);
      if (mId) return mId[1];
      const mSlug = u.pathname.match(/\/album\/([^/]+)/i);
      if (mSlug) return mSlug[1].replace(/\.php$/i, '').toLowerCase();
    } catch (_) {}
    return null;
  }

  function getDistinctAlbumPaths(el) {
    const set = new Set();
    el.querySelectorAll('a[href*="/album/"]').forEach((link) => {
      const id = extractAlbumIdFromHref(link.getAttribute('href'));
      if (id) set.add(id);
    });
    return set;
  }

  function findHighestSingleAlbumContainer(albumLink) {
    let cur = albumLink.parentElement;
    let best = null;
    for (let depth = 0; depth < 12 && cur && cur !== document.body; depth++) {
      if (cur.matches('main, #centerContent, .centerContent, .albumList, .listContainer, body, html')) break;
      const paths = getDistinctAlbumPaths(cur);
      if (paths.size === 1) {
        best = cur;
      } else if (paths.size > 1) {
        break;
      }
      cur = cur.parentElement;
    }
    return best;
  }

  function collectAllMainAlbumCards() {
    const cards = new Set();
    document.querySelectorAll('a[href*="/album/"]').forEach((a) => {
      if (a.closest('aside, #rightColumn, .rightColumn, .recentComments, nav, header, footer')) return;
      const card = findHighestSingleAlbumContainer(a);
      if (card && !card.closest('aside, #rightColumn, .rightColumn, .recentComments, nav, header, footer')) {
        cards.add(card);
      }
    });
    return Array.from(cards);
  }

  function extractAotyArtistAlbumFromRow(row) {
    let artist = '';
    let album = '';

    const titleEl = row.querySelector('.albumListTitle, h2, h3');
    if (titleEl) {
      const clone = titleEl.cloneNode(true);
      clone.querySelectorAll('.albumListRank, [class*="Rank"]').forEach(n => n.remove());
      const titleTxt = cleanText(clone.textContent || '').replace(/^#?\d{1,4}\s*\.\s*/, '').trim();
      const split = splitArtistAlbum(titleTxt);
      if (split) {
        artist = split.artist;
        album = split.album;
      }
    }

    if (!artist || !album) {
      const artEl = row.querySelector('.artistTitle');
      const albEl = row.querySelector('.albumTitle');
      if (artEl && albEl) {
        artist = cleanText(artEl.textContent || '');
        album = cleanText(albEl.textContent || '').replace(/^#?\d{1,4}\s*\.\s*/, '').trim();
      }
    }

    // Resilient link-based extraction for AOTY redesigned layouts (both "1. Album" + artist below and "Artist - Album" links)
    if (!artist || !album) {
      const albumLinks = Array.from(row.querySelectorAll('a[href*="/album/"]'))
        .map(a => cleanText(a.textContent || '').replace(/^#?\d{1,4}\s*\.\s*/, '').trim())
        .filter(t => t.length > 0 && !/^\d{1,3}(\s*\([\d,.]+[kKmM]?\))?$/.test(t));
      const artistLinks = Array.from(row.querySelectorAll('a[href*="/artist/"]'))
        .map(a => cleanText(a.textContent || ''))
        .filter(t => t.length > 0);

      for (const rawAlb of albumLinks) {
        const sp = splitArtistAlbum(rawAlb);
        if (sp) {
          if (!artist) artist = sp.artist;
          if (!album) album = sp.album;
          break;
        }
      }
      if (!artist && artistLinks.length > 0) {
        artist = [...new Set(artistLinks)].slice(0, 2).join(' & ');
      }
      if (!album && albumLinks.length > 0) {
        album = albumLinks[0];
      }
    }

    // Final text-line fallback: first line like "51. Artist - Album"
    if (!artist || !album) {
      const lines = (row.innerText || row.textContent || '').split(/\r?\n/).map(s => s.trim()).filter(Boolean);
      for (let i = 0; i < Math.min(lines.length, 3); i++) {
        const stripped = lines[i].replace(/^#?\d{1,4}\s*\.\s*/, '').trim();
        const sp = splitArtistAlbum(stripped);
        if (sp) {
          artist = sp.artist;
          album = sp.album;
          break;
        }
      }
    }

    // Guard against "Artist - Album" leaking into album when artist was already extracted separately
    if (artist && album) {
      const lowerArt = artist.toLowerCase();
      for (const sep of [' - ', ' – ', ' — ']) {
        if (album.toLowerCase().startsWith(lowerArt + sep)) {
          album = album.slice(artist.length + sep.length).trim();
          break;
        }
      }
    }

    return { artist, album };
  }

  function extractAotyRankFromRow(row) {
    const rankEl = row.querySelector('.albumListRank, [class*="Rank"], [class*="rank"]');
    if (rankEl) {
      const rm = (rankEl.textContent || '').match(/\b(\d{1,3})\b/);
      if (rm) return parseInt(rm[1], 10);
    }

    const titleEl = row.querySelector('.albumListTitle, .albumTitle, h2, h3');
    if (titleEl) {
      const tm = cleanText(titleEl.textContent || '').match(/^#?(\d{1,3})\s*\./);
      if (tm) return parseInt(tm[1], 10);
    }

    const lines = (row.innerText || row.textContent || '').split(/\r?\n/).map(s => s.trim()).filter(Boolean);
    for (let i = 0; i < Math.min(lines.length, 3); i++) {
      const lm = lines[i].match(/^#?(\d{1,3})\s*\./);
      if (lm) return parseInt(lm[1], 10);
    }

    return null;
  }

  function extractAotyUserScoreFromRow(row, isUserChartPage) {
    let aoty = null;
    let aotyCount = null;

    const parseFromBlock = (block, trustAsUser) => {
      const txt = cleanText(block.textContent || '');
      const lower = txt.toLowerCase();
      const cls = (block.className || '').toString().toLowerCase();
      const isExplicitCritic = lower.includes('critic score') || (cls.includes('critic') && !cls.includes('user'));
      if (isExplicitCritic) return false;

      const isExplicitUser = lower.includes('user score')
        || cls.includes('user')
        || Boolean(block.querySelector('[class*="user"], [class*="User"], [aria-label*="User" i], [title*="User" i]'));

      if (!trustAsUser && !isExplicitUser && !(lower.includes('rating') && !lower.includes('review'))) {
        return false;
      }

      // Pattern 1: compact badge e.g. "90 (24K)" / "90 (1.5K)" / "90 (842)"
      const compactMatch = txt.match(/\b(100|[1-9]\d)\s*\(\s*([\d,.]+)\s*([kKmM])?\s*\)/);
      if (compactMatch) {
        const val = parseInt(compactMatch[1], 10);
        if (val >= 1 && val <= 100) {
          aoty = val;
          aotyCount = parseCompactCount(compactMatch[2], compactMatch[3]);
          return true;
        }
      }

      // Pattern 2: explicit score element + optional "ratings" count
      const sv = block.querySelector('.scoreValue, .rating, [class*="scoreValue"], [class*="Score"]');
      const rawNum = sv ? cleanText(sv.textContent || '') : txt;
      const m = rawNum.match(/\b(100|[1-9]\d)\b/);
      if (m) {
        const val = parseInt(m[1], 10);
        if (val >= 1 && val <= 100) {
          aoty = val;
          const cm = txt.match(/([\d,.]+)\s*([kKmM])?\s+ratings?/i)
            || txt.match(/\(\s*([\d,.]+)\s*([kKmM])?\s*\)/);
          if (cm) aotyCount = parseCompactCount(cm[1], cm[2]);
          return true;
        }
      }
      return false;
    };

    const scoreBlocks = row.querySelectorAll('.ratingRow, .ratingBlock, .scoreBox, [class*="ratingRow"], [class*="scoreBox"], [class*="userScore"]');
    for (const block of scoreBlocks) {
      if (parseFromBlock(block, isUserChartPage)) {
        return { aoty, aotyCount };
      }
    }

    // Class-agnostic fallback for User Score chart pages (e.g. "90 (24K)" inside redesigned badge)
    if (isUserChartPage) {
      const rowTxt = getFullNodeText(row);
      const matches = rowTxt.matchAll(/\b(100|[1-9]\d)\s*\(\s*([\d,.]+)\s*([kKmM])?\s*\)/g);
      for (const cm of matches) {
        if (!cm[3] && /^(19|20)\d{2}$/.test(cm[2])) continue; // ignore release year like "21 (2011)"
        const val = parseInt(cm[1], 10);
        if (val >= 1 && val <= 100) {
          return { aoty: val, aotyCount: parseCompactCount(cm[2], cm[3]) };
        }
      }
    }

    return { aoty, aotyCount };
  }

  function extractAotyRatingsPage() {
    const path = location.pathname || '';
    const isUserChartPage = /\/ratings\/[^/]*user/i.test(path)
      || (document.title || '').toLowerCase().includes('by user score');

    const seen = new Set();
    const items = [];
    const processedRows = new Set();

    const collectFromRows = (nodeList) => {
      nodeList.forEach((row) => {
        if (processedRows.has(row)) return;
        processedRows.add(row);
        if (row.closest('aside, #rightColumn, .rightColumn, .recentComments, nav, header, footer')) return;
        const { artist, album } = extractAotyArtistAlbumFromRow(row);
        if (!artist || !album) return;

        const { aoty, aotyCount } = extractAotyUserScoreFromRow(row, isUserChartPage);
        if (!aoty) return;

        const key = `${artist.toLowerCase()}::${album.toLowerCase()}`;
        if (seen.has(key)) return;
        seen.add(key);

        items.push({ artist, album, aoty, aotyCount });
      });
    };

    // Always scan both known selectors AND distinct-album-ID single cards so no redesigned row is ever missed
    collectFromRows(document.querySelectorAll('.albumListRow, .albumBlock, .listItem'));
    if (isUserChartPage) {
      collectFromRows(collectAllMainAlbumCards());
    }

    return items.length > 0 ? { source: 'aoty_users', items } : null;
  }

  function extractAotySummaryListPage() {
    const path = location.pathname || '';
    let source = 'aoty_list';
    let year = null;

    if (/\/list\/summary\/2010s\/?/i.test(path)) {
      source = '2010s';
      year = 2010;
    } else {
      const ym = path.match(/\/list\/summary\/(\d{4})\/?/i);
      if (!ym) return null;
      year = parseInt(ym[1], 10);
      if (Number.isNaN(year) || year < 1960 || year > 2035) return null;
    }

    const seenRanks = new Set();
    const items = [];
    const collectFromRows = (nodeList) => {
      nodeList.forEach((row) => {
        if (row.closest('aside, #rightColumn, .rightColumn, .recentComments, nav, header, footer')) return;
        const rank = extractAotyRankFromRow(row);
        const { artist, album } = extractAotyArtistAlbumFromRow(row);
        if (!rank || rank < 1 || rank > 500 || !artist || !album) return;
        if (seenRanks.has(rank)) return;
        seenRanks.add(rank);
        items.push({ rank, artist, album });
      });
    };

    collectFromRows(document.querySelectorAll('.albumListRow, .albumBlock, .listSummaryRow, .summaryRow, .listItem'));
    collectFromRows(collectAllMainAlbumCards());

    items.sort((a, b) => a.rank - b.rank);
    return items.length > 0 ? { source, year, items } : null;
  }

  function parseCmUnits(raw) {
    if (raw === null || raw === undefined) return null;
    // Strip trailing date notes like "12,958,000 (12/29/26)" or parenthetical alternate units
    const primaryPart = String(raw).split('(')[0];
    const s = primaryPart.replace(/\s+/g, '').replace(/,/g, '');
    const mUnit = s.match(/^(\d+(?:\.\d+)?)(million|mil|m|k)$/i);
    if (mUnit) {
      const val = parseFloat(mUnit[1]);
      if (Number.isNaN(val) || val <= 0) return null;
      const u = mUnit[2].toLowerCase();
      const units = Math.round(val * (u === 'k' ? 1000 : 1000000));
      return units >= 10000 && units < 500000000 ? units : null;
    }
    const pureNum = parseInt(s, 10);
    if (!Number.isNaN(pureNum) && pureNum >= 10000 && pureNum < 500000000 && !/^(19|20)\d{2}$/.test(s)) {
      return pureNum;
    }
    return null;
  }

  function readCmCellUnits(td) {
    if (!td) return null;
    const sortVal = td.getAttribute('data-sort');
    if (sortVal && /^\d+$/.test(sortVal.trim())) {
      const parsed = parseCmUnits(sortVal.trim());
      if (parsed) return parsed;
    }
    return parseCmUnits(td.textContent || '');
  }

  function inferChartMastersArtist() {
    const path = (location.pathname || '').toLowerCase();
    // Never infer a single artist on multi-artist rankings/charts pages
    if (/^\/(?:top-album|top-songs|best-selling-artists|most-streamed|cspc-voting|category|tag|page)\b/.test(path)) {
      return '';
    }

    // Individual album URL: /album/<artist-slug>/<album-slug>/
    const albPath = path.match(/^\/album\/([^/]+)\/([^/]+)\/?/);
    if (albPath) {
      const breadcrumbArtist = document.querySelector('a[href*="-albums-and-songs-sales"], a[href*="/cspc-"], a.styledLink');
      if (breadcrumbArtist && cleanText(breadcrumbArtist.textContent)) {
        return cleanText(breadcrumbArtist.textContent);
      }
    }

    const h1 = document.querySelector('h1.entry-title, h1.post-title, h1');
    const raw = (h1 ? h1.textContent : document.title || '').replace(/\s+/g, ' ').trim();
    if (/^(?:top[-\s]selling|best[-\s]selling|most[-\s]streamed|all[-\s]time|chartmasters|search\s+results?)/i.test(raw)) {
      return '';
    }
    const cleaned = raw
      .replace(/\b(?:CSPC|albums?\s+and\s+songs?\s+sales|albums?\s+sales|discography|data|analysis|popularity\s+analysis|updated.*|chartmasters)\b.*/i, '')
      .replace(/^CSPC\s*[:\-–—]\s*/i, '')
      .replace(/[:\-–—|\s]+$/, '')
      .trim();
    return cleaned.length >= 2 && cleaned.length <= 60 ? cleaned : '';
  }

  function extractCmAlbumAndArtistFromCell(albumTd, explicitArtistText, fallbackArtist) {
    let album = '';
    let artist = cleanText(explicitArtistText || '');

    if (albumTd) {
      // Current ChartMasters cmdt-table format:
      // 1) Top albums multi-artist cell: <b>Thriller</b> <a href=".../edit-album/..."><img/></a><br><a class="styledLink">Michael Jackson</a>
      // 2) Artist discography cell: <a href=".../album/taylor-swift/taylor-swift/"><b>Taylor Swift</b></a>
      const boldEl = albumTd.querySelector('b, strong');
      if (boldEl) {
        album = cleanText(boldEl.textContent || '');
      }

      if (!artist) {
        const artistLink = albumTd.querySelector('a.styledLink')
          || Array.from(albumTd.querySelectorAll('a')).find((a) => {
            const href = (a.getAttribute('href') || '').toLowerCase();
            const txt = cleanText(a.textContent || '');
            if (!txt || href.includes('edit-album')) return false;
            if (boldEl && (a.contains(boldEl) || boldEl.contains(a))) return false;
            return true;
          });
        if (artistLink) {
          artist = cleanText(artistLink.textContent || '');
        }
      }

      // Plain-text fallback when cell has <b>Album</b><br>Artist without <a>
      if (album && !artist) {
        const clone = albumTd.cloneNode(true);
        clone.querySelectorAll('b, strong, a[href*="edit-album"], img, noscript').forEach(n => n.remove());
        const rem = cleanText(clone.textContent || '');
        if (rem && rem.toLowerCase() !== album.toLowerCase() && rem.length <= 60) {
          artist = rem;
        }
      }

      if (!album) {
        const fullTxt = cleanText(albumTd.textContent || '');
        if (!artist && fullTxt.includes(' - ')) {
          const sp = splitArtistAlbum(fullTxt);
          if (sp) {
            artist = sp.artist;
            album = sp.album;
          }
        } else {
          album = fullTxt;
        }
      }
    }

    if (!artist) artist = fallbackArtist || '';
    return { artist: cleanText(artist), album: cleanText(album) };
  }

  function extractChartMastersPage() {
    const tables = Array.from(document.querySelectorAll('table'));
    const fallbackArtist = inferChartMastersArtist();
    const byKey = new Map();

    const upsertItem = (artist, album, cspcEas, pureSales, isAuthoritativeEas) => {
      if (!artist || !album) return;
      if (/^(?:total|totals?|studio\s+albums?|other\s+lps?|compilations?|greatest\s+hits?\s*sum|others?|live\s+albums?|eps?|soundtracks?)$/i.test(album)) {
        return;
      }
      if (!cspcEas && !pureSales) return;
      const key = `${artist.toLowerCase()}::${album.toLowerCase()}`;
      const prev = byKey.get(key);
      if (!prev) {
        byKey.set(key, {
          artist,
          album,
          cspcEas: isAuthoritativeEas && cspcEas ? cspcEas : null,
          pureSales: pureSales || null,
          hasAuthoritativeEas: Boolean(isAuthoritativeEas && cspcEas),
          url: location.href
        });
      } else {
        if (isAuthoritativeEas && cspcEas) {
          prev.cspcEas = cspcEas;
          prev.hasAuthoritativeEas = true;
        }
        if (pureSales && (!prev.pureSales || isAuthoritativeEas)) {
          prev.pureSales = pureSales;
        }
      }
    };

    // Classify every table first so true Total EAS / CSPC album tables always take precedence over Pure Sales tables,
    // and Singles / Tracks tables are strictly skipped.
    const classified = [];
    tables.forEach((table) => {
      const headerRow = table.querySelector('thead tr') || table.querySelector('tr');
      if (!headerRow) return;
      const headerCells = Array.from(headerRow.querySelectorAll('th, td'));
      const headers = headerCells.map(th => cleanText(th.textContent || '').toLowerCase());
      if (headers.length < 2) return;

      // Strictly skip Physical Singles / Digital Singles / Songs / Tracks tables
      const isSingleTable = headers.some(h => /^(?:single|singles|track|tracks|song|songs)$/.test(h));
      if (isSingleTable) return;

      const iArtist = headers.findIndex(h => /^(?:artist|act|performer)s?$/.test(h) || /\bartist\b|\bact\b|\bperformer\b/.test(h));
      const iAlbum = headers.findIndex(h => /^(?:album|title|release)$/.test(h) || (/\balbum\b|\btitle\b|\brelease\b/.test(h) && !/\btype\b|\bsales\b|\beas\b|\bunits\b/.test(h)));

      // Match exact Total EAS / CSPC column BEFORE partial columns like "Studio albums (EAS)" or "Other LPs (EAS)"
      let iTotalEas = headers.findIndex(h => /^(?:total\s+eas|cspc|eas|global\s+sales)$/.test(h));
      if (iTotalEas < 0) {
        iTotalEas = headers.findIndex(h => /\btotal\s+eas\b|\bcspc\b|\bequivalent\b|\bglobal\s+sales\b/.test(h));
      }

      // Match Studio album pure sales column (never match "Physical singles")
      let iPure = headers.findIndex(h => /\bstudio\s+albums?\b|\bpure\s+(?:album\s+)?sales\b|\balbum\s+sales\b|\bunits\s+sold\b/.test(h) && !/\bsingle/i.test(h));
      if (iPure < 0) {
        iPure = headers.findIndex(h => /^(?:sales|units|pure)$/.test(h));
      }

      // Also support cmdt-table rows that carry explicit data-key="album" / data-key="cspc" / data-key="eas"
      const sampleRow = table.querySelector('tbody tr:not(.cmdt-detail-row)') || table.querySelector('tr:not(.cmdt-detail-row)');
      const hasCmdtEas = Boolean(sampleRow && sampleRow.querySelector('td[data-key="cspc"], td[data-key="eas"]'));
      const hasCmdtAlbum = Boolean(sampleRow && sampleRow.querySelector('td[data-key="album"]'));

      if (iAlbum < 0 && !hasCmdtAlbum) return;
      if (iTotalEas < 0 && iPure < 0 && !hasCmdtEas) return;

      const priority = (iTotalEas >= 0 || hasCmdtEas) ? 1 : 2;
      classified.push({ table, headerRow, iArtist, iAlbum, iTotalEas, iPure, priority });
    });

    // Process Priority 1 (Total EAS / CSPC tables) before Priority 2 (Pure Sales tables)
    classified.sort((a, b) => a.priority - b.priority);

    classified.forEach(({ table, headerRow, iArtist, iAlbum, iTotalEas, iPure, priority }) => {
      const bodyRows = table.querySelectorAll('tbody tr, tr');
      bodyRows.forEach((tr) => {
        if (tr === headerRow || tr.classList.contains('cmdt-detail-row')) return;
        const tdEls = Array.from(tr.querySelectorAll(':scope > td, :scope > th'));
        if (tdEls.length < 2) return;

        const albumTd = tr.querySelector('td[data-key="album"]') || (iAlbum >= 0 && iAlbum < tdEls.length ? tdEls[iAlbum] : null);
        if (!albumTd) return;

        const artistTd = tr.querySelector('td[data-key="artist"]') || (iArtist >= 0 && iArtist < tdEls.length ? tdEls[iArtist] : null);
        const { artist, album } = extractCmAlbumAndArtistFromCell(albumTd, artistTd ? artistTd.textContent : '', fallbackArtist);
        if (!artist || !album) return;

        const easTd = tr.querySelector('td[data-key="cspc"], td[data-key="eas"]')
          || (iTotalEas >= 0 && iTotalEas < tdEls.length ? tdEls[iTotalEas] : null);
        const pureTd = tr.querySelector('td[data-key="studio"], td[data-key="sales"]')
          || (iPure >= 0 && iPure < tdEls.length ? tdEls[iPure] : null);

        const cspcEas = readCmCellUnits(easTd);
        const pureSales = readCmCellUnits(pureTd);
        const isAuthoritativeEas = priority === 1 && Boolean(cspcEas);
        upsertItem(artist, album, cspcEas, pureSales, isAuthoritativeEas);
      });
    });

    // Fallback for individual ChartMasters album pages (/album/<artist>/<album>/) that display summary cards instead of tables
    if (byKey.size === 0 && /^\/album\/[^/]+\/[^/]+/i.test(location.pathname || '')) {
      const h1 = document.querySelector('h1.entry-title, h1.post-title, h1');
      const albumTitle = h1 ? cleanText(h1.textContent || '').replace(/\s*[-–—|].*$/, '').trim() : '';
      const artistName = fallbackArtist;
      const bodyTxt = document.body ? (document.body.innerText || '') : '';
      const easM = bodyTxt.match(/Total\s+EAS[\s:\r\n]+([\d,]+(?:\.\d+)?\s*(?:million|mil|m|k)?)/i);
      const pureM = bodyTxt.match(/Studio\s+albums?\s*\(EAS\)[\s:\r\n]+([\d,]+(?:\.\d+)?\s*(?:million|mil|m|k)?)/i);
      const eas = easM ? parseCmUnits(easM[1]) : null;
      const pure = pureM ? parseCmUnits(pureM[1]) : null;
      if (artistName && albumTitle && (eas || pure)) {
        upsertItem(artistName, albumTitle, eas, pure, Boolean(eas));
      }
    }

    const items = Array.from(byKey.values()).map(({ artist, album, cspcEas, pureSales, url }) => ({
      artist,
      album,
      cspcEas,
      pureSales,
      url
    }));
    return items.length > 0 ? { source: 'chartmasters', items } : null;
  }

  let hasSyncedThisPage = false;
  let lastSyncedSignature = '';

  async function run(isManual = false) {
    const host = location.hostname;
    const path = location.pathname;
    let payload = null;

    if (host.includes('rateyourmusic.com')) {
      if (path.startsWith('/release/')) payload = extractRymAlbumPage();
      else if (path.startsWith('/charts/')) payload = extractRymChartsPage();
    } else if (host.includes('albumoftheyear.org')) {
      if (path.startsWith('/album/')) payload = extractAotyAlbumPage();
      else if (path.startsWith('/ratings/')) payload = extractAotyRatingsPage();
      else if (path.startsWith('/list/summary/')) payload = extractAotySummaryListPage();
    } else if (host.includes('chartmasters.org')) {
      payload = extractChartMastersPage();
    }

    if (!payload || !payload.items || payload.items.length === 0) {
      if (isManual) showSyncedBadge('未在当前页面识别到可同步榜单数据');
      return false;
    }

    const sig = `${payload.source}:${payload.year || ''}:${payload.items.length}:` + payload.items
      .map(it => `${it.artist || ''}|${it.album || ''}|${it.cspcEas || 0}|${it.pureSales || 0}|${it.aoty || 0}|${it.rym || 0}|${it.rank || 0}`)
      .join(';');
    if (!isManual && sig === lastSyncedSignature) {
      return true;
    }

    const port = await findCompanionPort();
    if (!port) {
      if (isManual) showSyncedBadge('未检测到本地 Sleeve Note 运行 (47832–47836)');
      return false;
    }

    const sendPayload = { source: payload.source, year: payload.year, items: payload.items };
    try {
      const res = await gmRequest({
        method: 'POST',
        url: `http://127.0.0.1:${port}/sync`,
        headers: { 'Content-Type': 'application/json' },
        data: JSON.stringify(sendPayload),
        timeout: 6000
      });
      if (res.status === 200) {
        const data = JSON.parse(res.responseText || '{}');
        if (data.ok && data.imported > 0) {
          hasSyncedThisPage = true;
          lastSyncedSignature = sig;
          if (payload.source === 'chartmasters') {
            const easCnt = payload.items.filter(x => x.cspcEas > 0).length;
            const pureOnlyCnt = payload.items.filter(x => !(x.cspcEas > 0) && x.pureSales > 0).length;
            const detail = easCnt > 0 && pureOnlyCnt > 0
              ? `（CSPC ${easCnt} / 纯销 ${pureOnlyCnt}）`
              : (pureOnlyCnt > 0 ? '（纯销）' : '（CSPC）');
            showSyncedBadge(`✓ 已同步至 Sleeve Note · ${data.imported} 张${detail}`);
          } else {
            showSyncedBadge(`✓ 已同步至 Sleeve Note · ${data.imported} 张`);
          }
          return true;
        }
        if (isManual) showSyncedBadge(`伴侣已响应，本次未导入新条目 (0 张)`);
      } else if (isManual) {
        showSyncedBadge(`同步失败：HTTP ${res.status}`);
      }
    } catch (err) {
      if (isManual) showSyncedBadge(`同步请求异常：${err && err.message ? err.message : '网络错误'}`);
    }
    return false;
  }

  if (typeof GM_registerMenuCommand === 'function') {
    GM_registerMenuCommand('🔄 立即同步当前页面到伴侣', () => run(true));
  }

  setTimeout(async () => {
    const ok = await run(false);
    if (!ok && !hasSyncedThisPage) {
      setTimeout(() => { if (!hasSyncedThisPage) run(false); }, 1800);
    }
  }, 700);

  // Re-sync automatically when ChartMasters interactive tables (cmdt-table) finish lazy loading or paginate/filter
  if (location.hostname.includes('chartmasters.org') && typeof MutationObserver === 'function') {
    let cmDebounce = null;
    const observer = new MutationObserver(() => {
      if (cmDebounce) clearTimeout(cmDebounce);
      cmDebounce = setTimeout(() => { run(false); }, 900);
    });
    if (document.body) {
      observer.observe(document.body, { childList: true, subtree: true });
    }
  }
})();
