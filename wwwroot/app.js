(() => {
  'use strict';

  const DEFAULT_SECTION_ORDER = ['critics', 'awards', 'commercial', 'single', 'rating', 'stats'];
  const SECTION_META = {
    critics:    { label: '乐评与榜单' },
    awards:     { label: '全球奖项' },
    commercial: { label: '专辑商业与销量' },
    single:     { label: '单曲榜单与流媒' },
    rating:     { label: '我的评分' },
    stats:      { label: '聆听统计' }
  };

  function normalizeSectionOrder(raw) {
    const valid = new Set(DEFAULT_SECTION_ORDER);
    const out = [];
    const seen = new Set();
    if (Array.isArray(raw)) {
      raw.forEach((item) => {
        const key = String(item || '').trim().toLowerCase();
        if (valid.has(key) && !seen.has(key)) {
          seen.add(key);
          out.push(key);
        }
      });
    }
    DEFAULT_SECTION_ORDER.forEach((key) => {
      if (!seen.has(key)) out.push(key);
    });
    return out;
  }

  // 判断当前曲目是否应将“商业与单曲榜单”置顶（仅在用户开启 prioritizeCommercialForMainstreamPop 时生效）
  // 3 层规则：前置兜底 -> 专辑级高分乐评护城河（一票否决）-> 流派与商业体量拆分触发（取消日韩语种盲判，防止同专切歌跳动）
  function isMainstreamPopTrack(np, c, lm, ta, hasCommercial, hasSingle) {
    // 前置兜底：既无商业数据也无单曲榜单数据时不触发置顶
    if (!hasCommercial && !hasSingle) return false;

    // 第一层：高分乐评护城河（专辑级一票否决，命中任一条直接返回 false，保持乐评优先）
    if (c) {
      const hasHighCriticScore =
        c.metacriticScore >= 85
        || c.metacriticMustHear === true
        || c.pitchforkScore >= 8.3
        || c.pitchforkBnm === true
        || c.pitchforkBnr === true;
      const hasCanonStatus =
        c.rs500Rank > 0
        || (c.mtc2000sRank > 0 && c.mtc2000sRank <= 20)
        || (c.aoty2010sRank > 0 && c.aoty2010sRank <= 20);
      const hasYearEndConsensus =
        (Array.isArray(c.yearEndLists) && c.yearEndLists.length >= 8)
        || (c.aotyYearEndRank > 0 && c.aotyYearEndRank <= 15);
      const hasHighCommunityScore =
        (c.rymScore >= 3.85 && (c.rymRatingCount == null || c.rymRatingCount >= 1000))
        || (c.aotyUserScore >= 84 && (c.aotyUserRatingCount == null || c.aotyUserRatingCount >= 1000));

      if (hasHighCriticScore || hasCanonStatus || hasYearEndConsensus || hasHighCommunityScore) {
        return false;
      }
    }

    // 第二层：取消日韩语种盲判，清晰拆分流派与专辑/单曲商业体量
    const genreText = [
      c && c.primaryGenre,
      ...(c && Array.isArray(c.subgenres) ? c.subgenres : []),
      np && np.genre
    ].filter(Boolean).join(' | ').toLowerCase();

    const isIndieOrArt = /\b(?:indie\s*pop|art\s*pop|dream\s*pop|chamber\s*pop|noise\s*pop|indie\s*rock|alternative\s*rock|art\s*rock|progressive\s*rock|post-rock|post-punk|shoegaze|experimental|avant-garde|metal|jazz|classical|ambient|folk)\b|独立|后摇|盯鞋|实验|爵士|古典|金属|民谣/i.test(genreText);
    const isPopGenre = /\b(?:pop|dance-pop|synth-pop|electropop|teen\s*pop|k-pop|kpop|j-pop|jpop|mandopop|cantopop|c-pop|disco|nu-disco|bubblegum|hyperpop|r&b|contemporary\s*r&b)\b|流行|华语流行|国语流行|粤语流行/i.test(genreText);

    const isAlbumCommercialHeavy = Boolean(
      (c && (
        (c.billboard200Peak > 0 && c.billboard200Peak <= 3)
        || c.oriconPeak === 1
        || (Array.isArray(c.ifpiAlbumRanks) && c.ifpiAlbumRanks.length > 0)
        || c.riaaUnits >= 2000000
        || c.riajUnits >= 250000
        || c.cmCspcTotal >= 5000000
      ))
      || (lm && lm.spotify && lm.spotify.albumStreams >= 1000000000)
      || (lm && lm.hddWeekly && lm.hddWeekly.rank > 0 && lm.hddWeekly.rank <= 10)
      || (lm && lm.appleMusicUsAlbumRealtime && lm.appleMusicUsAlbumRealtime.rank > 0 && lm.appleMusicUsAlbumRealtime.rank <= 10)
      || (lm && lm.appleMusicGlobalAlbumDaily && lm.appleMusicGlobalAlbumDaily.rank > 0 && lm.appleMusicGlobalAlbumDaily.rank <= 10)
    );

    const isSingleMegaSmash = Boolean(
      (ta && ta.hot100Run && ta.hot100Run.peak > 0 && ta.hot100Run.peak <= 10)
      || (ta && ta.spotifyDaily && ta.spotifyDaily.peak > 0 && ta.spotifyDaily.peak <= 20)
      || (ta && ta.melonWeeklyRun && ta.melonWeeklyRun.peak > 0 && ta.melonWeeklyRun.peak <= 10)
      || (ta && ta.melonMonthlyRun && ta.melonMonthlyRun.peak > 0 && ta.melonMonthlyRun.peak <= 10)
      || (ta && ta.bbJapanRun && ta.bbJapanRun.peak > 0 && ta.bbJapanRun.peak <= 10)
      || Boolean(ta && ta.oriconSingleNo1)
      || (ta && Array.isArray(ta.ifpiSingleRanks) && ta.ifpiSingleRanks.length > 0)
      || (lm && lm.spotify && lm.spotify.trackStreams >= 300000000)
      || (lm && lm.melonRealtime && lm.melonRealtime.rank > 0 && lm.melonRealtime.rank <= 20)
      || (lm && lm.melonDaily && lm.melonDaily.rank > 0 && lm.melonDaily.rank <= 20)
      || (lm && lm.appleMusicUsSongRealtime && lm.appleMusicUsSongRealtime.rank > 0 && lm.appleMusicUsSongRealtime.rank <= 20)
      || (lm && lm.appleMusicGlobalSongDaily && lm.appleMusicGlobalSongDaily.rank > 0 && lm.appleMusicGlobalSongDaily.rank <= 20)
    );

    // 第三层：触发商业与单曲榜单置顶的 3 个条件
    // 条件 A：标准主流流行
    if (isPopGenre && !isIndieOrArt) return true;

    // 条件 B1：专辑商业体量碾压 + 乐评平平或缺失
    if (isAlbumCommercialHeavy && !isIndieOrArt && !(c && (c.metacriticScore >= 80 || c.pitchforkScore >= 8.0))) {
      return true;
    }

    // 条件 B2：单曲爆单兜底，仅在专辑完全缺少欧美专业媒体乐评时生效，防止同专切歌时板块乱跳
    if (isSingleMegaSmash && !isIndieOrArt && !(c && (c.metacriticScore != null || c.pitchforkScore != null || c.rollingStoneScore != null || c.slantScore != null))) {
      return true;
    }

    return false;
  }

  function resolveEffectiveSectionOrder(settings, np, c, lm, ta, hasCommercial, hasSingle) {
    const base = normalizeSectionOrder(settings && settings.sectionOrder);
    if (settings && settings.prioritizeCommercialForMainstreamPop !== false
      && isMainstreamPopTrack(np, c, lm, ta, hasCommercial, hasSingle)) {
      const dataSet = new Set(['critics', 'awards', 'commercial', 'single']);
      const slotIndices = [];
      base.forEach((key, idx) => {
        if (dataSet.has(key)) slotIndices.push(idx);
      });
      const chartKeys = base.filter(k => k === 'commercial' || k === 'single');
      const criticAwardKeys = base.filter(k => k === 'critics' || k === 'awards');
      const reorderedData = [...chartKeys, ...criticAwardKeys];
      const next = [...base];
      slotIndices.forEach((slotIdx, i) => {
        next[slotIdx] = reorderedData[i];
      });
      return next;
    }
    return base;
  }

  function applySectionOrder(effectiveOrder) {
    let maxDataOrder = 10;
    const setOrder = (id, ord) => {
      const el = $(id);
      if (el) el.style.order = String(ord);
    };
    effectiveOrder.forEach((key, idx) => {
      const baseOrd = (idx + 1) * 10;
      if (key === 'critics') {
        setOrder('criticsCard', baseOrd);
        if (baseOrd > maxDataOrder) maxDataOrder = baseOrd;
      } else if (key === 'awards') {
        setOrder('grammyCard', baseOrd);
        setOrder('gmaCard', baseOrd + 1);
        setOrder('krAwardsCard', baseOrd + 2);
        setOrder('jpAwardsCard', baseOrd + 3);
        if (baseOrd + 3 > maxDataOrder) maxDataOrder = baseOrd + 3;
      } else if (key === 'commercial') {
        setOrder('commercialCard', baseOrd);
        if (baseOrd > maxDataOrder) maxDataOrder = baseOrd;
      } else if (key === 'single') {
        setOrder('singleCard', baseOrd);
        if (baseOrd > maxDataOrder) maxDataOrder = baseOrd;
      } else if (key === 'rating') {
        setOrder('ratingCard', baseOrd);
      } else if (key === 'stats') {
        setOrder('statsCard', baseOrd);
      }
    });
    setOrder('sourcesRow', maxDataOrder + 5);
  }

  function renderSectionOrderEditor() {
    const listEl = $('sectionOrderList');
    if (!listEl) return;
    listEl.innerHTML = editingSectionOrder.map((key, idx) => {
      const label = (SECTION_META[key] && SECTION_META[key].label) || key;
      const disableUp = idx === 0 ? ' disabled' : '';
      const disableDown = idx === editingSectionOrder.length - 1 ? ' disabled' : '';
      return `<div class="section-order-item">
        <div class="section-order-info">
          <span class="section-order-rank">${idx + 1}</span>
          <span class="section-order-name">${escapeHtml(label)}</span>
        </div>
        <div class="section-order-btns">
          <button type="button" class="order-move-btn" data-move-dir="-1" data-move-idx="${idx}" title="上移"${disableUp}>↑</button>
          <button type="button" class="order-move-btn" data-move-dir="1" data-move-idx="${idx}" title="下移"${disableDown}>↓</button>
        </div>
      </div>`;
    }).join('');
  }

  const DEFAULT_THRESHOLDS = {
    minMetacritic: 75,
    minPitchfork: 7.5,
    minRollingStone: 3.5,
    minSlant: 3.5,
    minRym: 3.50,
    minAotyUser: 75,
    minMusicBrainz: 3.50,
    maxYearEndRank: 50,
    maxAoty2010sRank: 100,
    maxBillboard200Peak: 20,
    minCmSalesMillions: 0.5,
    showRymScore: false,
    showCertifiedSalesFallback: false,
    showGrammyNominations: true,
    showGmaNominations: true,
    showEastAsianAwardNominations: true
  };

  function makeVinylCover(c1, c2, c3, initials) {
    const svg = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 240 240"><defs><radialGradient id="rg1" cx="25%" cy="20%" r="85%"><stop offset="0%" stop-color="${c1}"/><stop offset="55%" stop-color="${c2}"/><stop offset="100%" stop-color="${c3}"/></radialGradient><radialGradient id="rg2" cx="80%" cy="85%" r="65%"><stop offset="0%" stop-color="${c1}" stop-opacity="0.55"/><stop offset="100%" stop-color="${c3}" stop-opacity="0"/></radialGradient></defs><rect width="240" height="240" fill="url(#rg1)"/><rect width="240" height="240" fill="url(#rg2)"/><circle cx="120" cy="120" r="88" fill="rgba(12,12,16,0.42)" stroke="rgba(255,255,255,0.14)" stroke-width="1"/><circle cx="120" cy="120" r="70" fill="none" stroke="rgba(255,255,255,0.06)" stroke-width="0.9"/><circle cx="120" cy="120" r="52" fill="none" stroke="rgba(255,255,255,0.06)" stroke-width="0.9"/><circle cx="120" cy="120" r="32" fill="${c1}"/><circle cx="120" cy="120" r="5" fill="rgba(12,12,16,0.78)"/><text x="120" y="125" text-anchor="middle" font-family="sans-serif" font-size="13" font-weight="700" fill="rgba(255,255,255,0.92)" letter-spacing="1.4">${initials}</text></svg>`;
    return `data:image/svg+xml;utf8,${encodeURIComponent(svg)}`;
  }

  const DEMO_ALBUMS = [
    {
      nowPlaying: {
        isConnected: true,
        isPlaying: true,
        status: 'Playing',
        trackKey: 'kendrick lamar::wesleys theory',
        albumKey: 'kendrick lamar::to pimp a butterfly',
        artistKey: 'kendrick lamar',
        title: "Wesley's Theory (feat. George Clinton & Thundercat)",
        artist: 'Kendrick Lamar',
        album: 'To Pimp a Butterfly',
        releaseYear: 2015,
        albumTrackCount: 16,
        positionSeconds: 118,
        durationSeconds: 287,
        artworkDataUrl: makeVinylCover('#c89f54', '#39465d', '#151923', 'KL'),
        artworkRemoteUrl: null
      },
      palette: [[196, 152, 74], [92, 108, 134], [28, 34, 46]],
      critics: {
        wikipediaUrl: 'https://en.wikipedia.org/wiki/To_Pimp_a_Butterfly',
        rymUrl: 'https://rateyourmusic.com/search?searchterm=Kendrick+Lamar+To+Pimp+a+Butterfly',
        aotyUrl: 'https://www.albumoftheyear.org/search/albums/?q=Kendrick+Lamar+To+Pimp+a+Butterfly',
        metacriticScore: 96,
        primaryGenre: 'Hip-Hop',
        subgenres: ['Conscious Hip-Hop', 'Jazz Rap', 'Funk', 'Neo-Soul'],
        metacriticReviewCount: 44,
        metacriticMustHear: true,
        rs500Rank: 19,
        rs500Edition: '2023',
        pitchforkScore: 9.3,
        pitchforkBnm: true,
        rollingStoneScore: 4.5,
        slantScore: 4.5,
        rymScore: 4.38,
        rymRank: 2,
        rymRatingCount: 44206,
        aotyUserScore: 95,
        aotyUserRatingCount: 24800,
        musicBrainzScore: 4.45,
        musicBrainzVotes: 35,
        musicBrainzUrl: 'https://musicbrainz.org/release-group/d9103c72-3807-4378-9ce7-b6f3e8fdd547',
        aotyYearEndRank: 1,
        aotyYearEndYear: 2015,
        mtcYearEndRank: 1,
        mtcYearEndYear: 2015,
        aoty2010sRank: 1,
        aoty2010sPoints: 187,
        aoty2010sListsCount: 28,
        billboard200Peak: 1,
        billboard200WeeksAtNo1: 2,
        bb200PeakWeekUnits: 324000,
        bb200PeakWeekNote: '首周销量',
        bb200YearEndRanks: [
          { year: 2015, rank: 16 },
          { year: 2016, rank: 61 },
          { year: 2017, rank: 148 }
        ],
        riaaAward: '白金',
        riaaUnits: 1000000,
        riaaCertDate: 'February 1, 2016',
        riaaUrl: 'https://www.riaa.com/gold-platinum/?tab_active=default-award&ar=Kendrick+Lamar&ti=To+Pimp+a+Butterfly&format=Album&adv=SEARCH',
        bb200Run: {
          peak: 1, debutRank: 1, debutDate: '2015-04-04', lastDate: '2017-01-14',
          totalWeeks: 68, weeksAtNo1: 2, weeksInTop10: 11,
          points: [
            { date: '2015-04-04', rank: 1 }, { date: '2015-04-11', rank: 1 }, { date: '2015-04-18', rank: 2 },
            { date: '2015-04-25', rank: 3 }, { date: '2015-05-02', rank: 5 }, { date: '2015-05-16', rank: 9 },
            { date: '2015-06-06', rank: 12 }, { date: '2015-07-04', rank: 16 }, { date: '2015-08-08', rank: 24 },
            { date: '2015-09-12', rank: 31 }, { date: '2015-10-24', rank: 39 }, { date: '2015-12-19', rank: 28 },
            { date: '2016-02-27', rank: 6 }, { date: '2016-03-19', rank: 19 }, { date: '2016-05-21', rank: 46 },
            { date: '2016-08-20', rank: 62 }, { date: '2016-11-19', rank: 79 }, { date: '2017-01-14', rank: 88 }
          ]
        },
        cmCspcTotal: 9850000,
        cmPureSales: 2150000,
        cmUrl: 'https://chartmasters.org/?s=Kendrick+Lamar+To+Pimp+a+Butterfly',
        grammyWins: 5,
        grammyNominations: 11,
        grammyCeremony: 58,
        grammyYear: 2016,
        grammyAotyWin: false,
        grammyAotyNom: true,
        grammyHighlights: ['最佳说唱专辑 (获奖)', '年度专辑 (提名)'],
        grammyEntries: [
          { category: '最佳说唱专辑', won: true },
          { category: '最佳说唱表演', work: 'Alright', won: true },
          { category: '最佳说唱歌曲', work: 'Alright', won: true },
          { category: '最佳说唱/演唱合作', work: 'These Walls', won: true },
          { category: '年度专辑', won: false },
          { category: '年度歌曲', work: 'Alright', won: false },
          { category: '最佳音乐录影带', work: 'Alright', won: false }
        ],
        decade2010sLists: [
          { publication: 'Stereogum', rank: 1 },
          { publication: 'Paste', rank: 1 },
          { publication: 'Anthony Fantano', rank: 1 },
          { publication: 'Consequence', rank: 2 },
          { publication: 'SPIN', rank: 2 },
          { publication: 'Slant Magazine', rank: 2 },
          { publication: 'Rolling Stone', rank: 3 },
          { publication: 'Pitchfork', rank: 4 }
        ],
        yearEndLists: [
          { publication: 'Pitchfork', year: 2015, rank: 1 },
          { publication: 'Rolling Stone', year: 2015, rank: 1 },
          { publication: 'Slant Magazine', year: 2015, rank: 1 },
          { publication: 'The Guardian', year: 2015, rank: 1 }
        ]
      },
      stats: {
        trackPlayCount: 18,
        trackListenSeconds: 5120,
        albumPlayCount: 94,
        albumListenSeconds: 26800,
        albumTracksHeard: 16,
        albumTotalTracks: 16,
        todayListenSeconds: 3420
      },
      albumRating: { score: 9.5, note: '爵士放克与嘻哈叙事的巅峰之作' },
      trackRating: { score: 9.0, note: '开篇贝斯线一出就彻底沦陷' }
    },
    {
      nowPlaying: {
        isConnected: true,
        isPlaying: true,
        status: 'Playing',
        trackKey: 'lana del rey::venice bitch',
        albumKey: 'lana del rey::norman fucking rockwell',
        artistKey: 'lana del rey',
        title: 'Venice Bitch',
        artist: 'Lana Del Rey',
        album: 'Norman Fucking Rockwell!',
        releaseYear: 2019,
        albumTrackCount: 14,
        positionSeconds: 295,
        durationSeconds: 577,
        artworkDataUrl: makeVinylCover('#4a9fd6', '#214d7c', '#101d30', 'NFR'),
        artworkRemoteUrl: null
      },
      palette: [[74, 159, 214], [218, 178, 76], [28, 72, 118]],
      critics: {
        wikipediaUrl: 'https://en.wikipedia.org/wiki/Norman_Fucking_Rockwell!',
        rymUrl: 'https://rateyourmusic.com/search?searchterm=Lana+Del+Rey+Norman+Fucking+Rockwell',
        aotyUrl: 'https://www.albumoftheyear.org/search/albums/?q=Lana+Del+Rey+Norman+Fucking+Rockwell',
        metacriticScore: 87,
        primaryGenre: 'Alternative',
        subgenres: ['Soft Rock', 'Psychedelic Pop', 'Folk Rock', 'Baroque Pop'],
        metacriticReviewCount: 28,
        metacriticMustHear: true,
        rs500Rank: 321,
        rs500Edition: '2023',
        pitchforkScore: 9.4,
        pitchforkBnm: true,
        rollingStoneScore: 4.5,
        slantScore: 4.5,
        rymScore: 3.87,
        aotyUserScore: 89,
        aotyUserRatingCount: 19200,
        aotyYearEndRank: 1,
        aotyYearEndYear: 2019,
        mtcYearEndRank: 1,
        mtcYearEndYear: 2019,
        aoty2010sRank: 29,
        aoty2010sPoints: 33,
        aoty2010sListsCount: 14,
        billboard200Peak: 3,
        bb200PeakWeekUnits: 104000,
        bb200PeakWeekNote: '首周 · 含纯销 6.6 万',
        bb200Run: {
          peak: 3, debutRank: 3, debutDate: '2019-09-14', lastDate: '2020-12-26',
          totalWeeks: 36, weeksAtNo1: 0, weeksInTop10: 3,
          points: [
            { date: '2019-09-14', rank: 3 }, { date: '2019-09-21', rank: 8 }, { date: '2019-09-28', rank: 10 },
            { date: '2019-10-05', rank: 21 }, { date: '2019-10-12', rank: 32 }, { date: '2019-10-26', rank: 46 },
            { date: '2019-11-09', rank: 59 }, { date: '2019-11-30', rank: 78 }, { date: '2019-12-21', rank: 94 },
            { date: '2020-01-11', rank: 41 }, { date: '2020-02-08', rank: 34 }, { date: '2020-03-14', rank: 68 },
            { date: '2020-05-02', rank: 102 }, { date: '2020-07-11', rank: 138 }, { date: '2020-09-19', rank: 164 },
            { date: '2020-12-26', rank: 182 }
          ]
        },
        certifiedSalesUnits: 2850000,
        certifiedSalesRegions: 11,
        certifiedUsAward: 'US 白金',
        usReportedSales: 686000,
        certifiedSalesBreakdown: [
          { region: 'United States', award: '白金', units: 1000000 },
          { region: 'United Kingdom', award: '2× 白金', units: 600000 },
          { region: 'Brazil', award: '钻石', units: 160000 },
          { region: 'Canada', award: '2× 白金', units: 160000 },
          { region: 'Australia', award: '白金', units: 70000 },
          { region: 'Italy', award: '金唱片', units: 25000 },
          { region: 'Denmark', award: '白金', units: 20000 },
          { region: 'Austria', award: '白金', units: 15000 },
          { region: 'Belgium', award: '金唱片', units: 10000 }
        ],
        cmUrl: 'https://chartmasters.org/?s=Lana+Del+Rey+Norman+Fucking+Rockwell',
        grammyWins: 0,
        grammyNominations: 2,
        grammyCeremony: 62,
        grammyYear: 2020,
        grammyAotyWin: false,
        grammyAotyNom: true,
        grammyHighlights: ['年度专辑 (提名)', '年度歌曲 (提名)'],
        grammyEntries: [
          { category: '年度专辑', won: false },
          { category: '年度歌曲', work: 'Norman fucking Rockwell', won: false }
        ],
        decade2010sLists: [
          { publication: 'Slant Magazine', rank: 3 },
          { publication: 'Gorilla vs. Bear', rank: 6 },
          { publication: 'UPROXX', rank: 15 },
          { publication: 'Pitchfork', rank: 19 },
          { publication: 'Rolling Stone', rank: 32 },
          { publication: 'VICE', rank: 62 }
        ],
        yearEndLists: [
          { publication: 'Pitchfork', year: 2019, rank: 1 },
          { publication: 'The Guardian', year: 2019, rank: 1 },
          { publication: 'Slant Magazine', year: 2019, rank: 1 }
        ]
      },
      stats: {
        trackPlayCount: 27,
        trackListenSeconds: 14900,
        albumPlayCount: 112,
        albumListenSeconds: 31200,
        albumTracksHeard: 14,
        albumTotalTracks: 14,
        todayListenSeconds: 4100
      },
      albumRating: { score: 9.5, note: '加州落日与迷幻民谣的完美凝结' },
      trackRating: { score: 10.0, note: '九分半钟完全不够听' },
      liveMetrics: {
        spotify: {
          albumStreams: 3480000000,
          albumDaily: 2640000,
          trackStreams: 284000000,
          trackDaily: 196000,
          kworbAlbumsUrl: 'https://kworb.net/spotify/artist/00FQb4jTyendYWaN8pK0wa_albums.html',
          kworbSongsUrl: 'https://kworb.net/spotify/artist/00FQb4jTyendYWaN8pK0wa_songs.html'
        }
      }
    },
    {
      nowPlaying: {
        isConnected: true,
        isPlaying: true,
        status: 'Playing',
        trackKey: 'beyonce::im that girl',
        albumKey: 'beyonce::renaissance',
        artistKey: 'beyonce',
        title: "I'M THAT GIRL",
        artist: 'Beyoncé',
        album: 'RENAISSANCE',
        releaseYear: 2022,
        albumTrackCount: 16,
        positionSeconds: 40,
        durationSeconds: 208,
        artworkDataUrl: makeVinylCover('#9e141a', '#52070b', '#1c0204', 'REN'),
        artworkRemoteUrl: null
      },
      palette: [[168, 26, 32], [112, 14, 18], [48, 6, 8]],
      critics: {
        wikipediaUrl: 'https://en.wikipedia.org/wiki/Renaissance_(Beyonc%C3%A9_album)',
        rymUrl: 'https://rateyourmusic.com/search?searchterm=Beyonce+RENAISSANCE',
        aotyUrl: 'https://www.albumoftheyear.org/search/albums/?q=Beyonce+RENAISSANCE',
        metacriticScore: 91,
        primaryGenre: 'Pop',
        subgenres: ['Dance', 'House', 'R&B'],
        metacriticReviewCount: 26,
        metacriticMustHear: true,
        rs500Rank: 71,
        rs500Edition: '2023',
        pitchforkScore: 9.0,
        pitchforkBnm: true,
        rollingStoneScore: 4.5,
        slantScore: 4.0,
        rymScore: 3.74,
        aotyUserScore: 84,
        aotyUserRatingCount: 8600,
        aotyYearEndRank: 1,
        aotyYearEndYear: 2022,
        mtcYearEndRank: 1,
        mtcYearEndYear: 2022,
        billboard200Peak: 1,
        billboard200WeeksAtNo1: 1,
        bb200PeakWeekUnits: 332000,
        bb200PeakWeekNote: '首周销量',
        bb200YearEndRanks: [
          { year: 2022, rank: 21 },
          { year: 2023, rank: 22 },
          { year: 2024, rank: 177 }
        ],
        ifpiAlbumRanks: [
          { year: 2022, rank: 16, chart: 'global_album' }
        ],
        riaaAward: '2× 白金',
        riaaUnits: 2000000,
        riaaCertDate: 'December 17, 2024',
        riaaUrl: 'https://www.riaa.com/gold-platinum/?tab_active=default-award&ar=Beyonce&ti=RENAISSANCE&format=Album&adv=SEARCH',
        bb200Run: {
          peak: 1, debutRank: 1, debutDate: '2022-08-13', lastDate: '2024-03-09',
          totalWeeks: 80, weeksAtNo1: 1, weeksInTop10: 7,
          points: [
            { date: '2022-08-13', rank: 1 }, { date: '2022-08-20', rank: 3 }, { date: '2022-08-27', rank: 6 },
            { date: '2022-09-03', rank: 7 }, { date: '2022-09-17', rank: 9 }, { date: '2022-10-08', rank: 14 },
            { date: '2022-11-12', rank: 26 }, { date: '2022-12-24', rank: 38 }, { date: '2023-02-18', rank: 15 },
            { date: '2023-05-20', rank: 33 }, { date: '2023-08-05', rank: 18 }, { date: '2023-10-14', rank: 29 },
            { date: '2023-12-16', rank: 46 }, { date: '2024-03-09', rank: 68 }
          ]
        },
        cmCspcTotal: 5400000,
        cmPureSales: 980000,
        cmUrl: 'https://chartmasters.org/?s=Beyonce+RENAISSANCE',
        grammyWins: 4,
        grammyNominations: 9,
        grammyCeremony: 65,
        grammyYear: 2023,
        grammyAotyWin: false,
        grammyAotyNom: true,
        grammyHighlights: ['最佳舞曲/电子专辑 (获奖)', '年度专辑 (提名)'],
        grammyEntries: [
          { category: '最佳舞曲/电子专辑', won: true },
          { category: '最佳舞曲/电子制作', work: 'BREAK MY SOUL', won: true },
          { category: '最佳传统 R&B 表演', work: 'PLASTIC OFF THE SOFA', won: true },
          { category: '最佳 R&B 歌曲', work: 'CUFF IT', won: true },
          { category: '年度专辑', won: false },
          { category: '年度制作', work: 'BREAK MY SOUL', won: false },
          { category: '年度歌曲', work: 'BREAK MY SOUL', won: false },
          { category: '最佳 R&B 表演', work: "VIRGO'S GROOVE", won: false }
        ],
        yearEndLists: [
          { publication: 'Pitchfork', year: 2022, rank: 1 },
          { publication: 'Rolling Stone', year: 2022, rank: 1 },
          { publication: 'NPR Music', year: 2022, rank: 1 },
          { publication: 'The Guardian', year: 2022, rank: 1 }
        ]
      },
      stats: {
        trackPlayCount: 15,
        trackListenSeconds: 3120,
        albumPlayCount: 82,
        albumListenSeconds: 21800,
        albumTracksHeard: 16,
        albumTotalTracks: 16,
        todayListenSeconds: 2640
      },
      albumRating: { score: 9.0, note: '丝滑无缝的舞池史诗与黑人酷儿文化致敬' },
      trackRating: { score: 8.5, note: '开场气场直接拉满' },
      liveMetrics: {
        spotify: {
          albumStreams: 3942000000,
          albumDaily: 2180000,
          trackStreams: 162000000,
          trackDaily: 98400,
          kworbAlbumsUrl: 'https://kworb.net/spotify/artist/6vWDO969PvNqNYHIOW5v0m_albums.html',
          kworbSongsUrl: 'https://kworb.net/spotify/artist/6vWDO969PvNqNYHIOW5v0m_songs.html'
        },
        hddWeekly: {
          rank: 18,
          activity: 41200,
          pureAlbums: 8600,
          changePct: '+12%',
          chartDate: '2026-12-24'
        },
        hddYtd: {
          rank: 34,
          activity: 1185000,
          pureAlbums: 245000,
          chartDate: '2026-12-10'
        }
      }
    },
    {
      nowPlaying: {
        isConnected: true,
        isPlaying: true,
        status: 'Playing',
        trackKey: '周杰伦::爱在西元前',
        albumKey: '周杰伦::范特西',
        artistKey: '周杰伦',
        title: '爱在西元前',
        artist: '周杰伦',
        album: '范特西',
        releaseYear: 2001,
        albumTrackCount: 10,
        positionSeconds: 92,
        durationSeconds: 234,
        artworkDataUrl: makeVinylCover('#b5332a', '#4d1414', '#16090b', 'FTX'),
        artworkRemoteUrl: null
      },
      palette: [[181, 51, 42], [116, 40, 38], [32, 14, 16]],
      critics: {
        primaryGenre: 'Mandopop',
        subgenres: ['R&B', 'Pop', 'Hip-Hop'],
        gmaWins: 5,
        gmaNominations: 9,
        gmaCeremony: 13,
        gmaYear: 2002,
        gmaAlbumOfYearWin: true,
        gmaMandarinAlbumWin: false,
        gmaBestAlbumNom: true,
        gmaEntries: [
          { category: '最佳流行音乐演唱专辑奖', won: true },
          { category: '最佳专辑制作人奖', won: true },
          { category: '最佳编曲人奖', work: '双截棍', recipient: '锺兴民', won: true },
          { category: '最佳作词人奖', work: '威廉古堡', recipient: '方文山', won: true },
          { category: '最佳作曲人奖', work: '爱在西元前', won: true },
          { category: '最佳国语男演唱人奖', won: false },
          { category: '最佳编曲人奖', work: '威廉古堡', recipient: '洪敬尧', won: false },
          { category: '最佳作词人奖', work: '上海一九四三', recipient: '方文山', won: false },
          { category: '最佳作词人奖', work: '爱在西元前', recipient: '方文山', won: false }
        ]
      },
      stats: {
        trackPlayCount: 31,
        trackListenSeconds: 7250,
        albumPlayCount: 128,
        albumListenSeconds: 30400,
        albumTracksHeard: 10,
        albumTotalTracks: 10,
        todayListenSeconds: 1860
      },
      albumRating: { score: 9.8, note: '华语流行划时代神专，第13届金曲奖五项大奖横扫' },
      trackRating: { score: 9.5, note: '古巴比伦汉摩拉比法典，旋律记忆点永恒' }
    },
    {
      nowPlaying: {
        isConnected: true,
        isPlaying: true,
        status: 'Playing',
        trackKey: '藤井風::きらり',
        albumKey: '藤井風::love all serve all',
        artistKey: '藤井風',
        title: 'きらり',
        artist: '藤井風',
        album: 'LOVE ALL SERVE ALL',
        releaseYear: 2022,
        albumTrackCount: 11,
        positionSeconds: 78,
        durationSeconds: 231,
        artworkDataUrl: makeVinylCover('#3d8b6e', '#1e4a44', '#0d1e20', 'LASA'),
        artworkRemoteUrl: null
      },
      palette: [[61, 139, 110], [34, 86, 76], [16, 36, 36]],
      critics: {
        primaryGenre: 'J-Pop',
        subgenres: ['R&B', 'Funk', 'Soul'],
        jpAwardWins: 2,
        jpAwardNominations: 3,
        jpAwardMajorWin: true,
        jpAwardEntries: [
          { award: 'MAJ', ceremony: 1, year: 2025, category: '最优秀专辑赏', won: true, major: true },
          { award: 'CDSA', ceremony: 15, year: 2023, category: '大赏〈赤〉', won: true, major: true },
          { award: 'MAJ', ceremony: 2, year: 2026, category: '最优秀长青热门专辑赏', won: false, major: false }
        ]
      },
      trackAccolades: {
        isJapaneseTrack: true,
        jpSingleAwards: []
      },
      stats: {
        trackPlayCount: 24,
        trackListenSeconds: 5544,
        albumPlayCount: 96,
        albumListenSeconds: 22100,
        albumTracksHeard: 11,
        albumTotalTracks: 11,
        todayListenSeconds: 920
      },
      albumRating: { score: 9.0, note: '日本 CD 店大赏 + 首届 MAJ 年度最佳专辑双料得主' },
      trackRating: { score: 8.9, note: '轻盈律动与钢琴编配百听不厌' }
    }
  ];

  let appState = {
    nowPlaying: { isConnected: false },
    critics: null,
    liveMetrics: null,
    trackAccolades: null,
    isLoadingCritics: false,
    stats: {},
    albumRating: null,
    trackRating: null,
    settings: {
      dockSide: 'right',
      theme: 'dark',
      showHiddenByDefault: false,
      autoHideWhenAppleMusicClosed: true,
      useVerifiedUserScoreSnapshot: true,
      showAlbumGenres: true,
      panelWidth: 368,
      sectionOrder: [...DEFAULT_SECTION_ORDER],
      prioritizeCommercialForMainstreamPop: true,
      thresholds: { ...DEFAULT_THRESHOLDS }
    },
    dock: { isDrawerMode: false, isCollapsed: false, side: 'right' }
  };

  let editingSectionOrder = [...DEFAULT_SECTION_ORDER];

  let ratingTarget = 'album'; // 'album' or 'track'
  let showHiddenCritics = false;
  let yearEndExpanded = false;
  let decadeListsExpanded = false;
  let bb200ChartExpanded = false;
  let activeYearEndChart = null; // 'bb200ye' | 'ifpiAlbum' | null
  let activeSingleChart = null; // 'hot100' | 'uk' | 'spoDaily' | null
  let activeSingleYearEndChart = null; // 'hot100ye' | 'ifpiSingle' | null
  let certBreakdownExpanded = false;
  let grammyExpanded = false;
  let gmaExpanded = false;
  let krAwardsExpanded = false;
  let jpAwardsExpanded = false;
  let demoMode = false;
  let demoIndex = 0;
  let archiveData = null;
  let archiveTab = 'topTracks';
  let archiveQuery = '';
  let lastExtractedCover = '';
  let lastCriticsSig = '';
  let toastTimer = null;
  let collapseExitTimer = null;
  let panelEnterTimer = null;
  let panelEnterRaf = null;
  let shellAnimatingTimer = null;
  let ambientCanvas = null;
  let activeBackdropSlot = 'a';
  let lastBackdropKey = '';
  let lastAnimatedAlbumKey = '';
  let lastAnimatedTrackKey = '';
  let swapRaf = null;
  let edgePillTimer = null;
  let activeCollapseSeq = null;
  let wasCollapsedState = false;
  const chartClearTimers = new Map();
  const chartOpenRafs = new Map();
  const modalCloseTimers = new Map();

  const $ = (id) => document.getElementById(id);

  function postHost(type, payload = {}) {
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage({ type, ...payload });
    }
  }

  function markShellAnimating(durationMs = 260) {
    const shell = $('appShell');
    if (!shell) return;
    shell.classList.add('is-animating');
    clearTimeout(shellAnimatingTimer);
    shellAnimatingTimer = setTimeout(() => {
      shellAnimatingTimer = null;
      shell.classList.remove('is-animating');
    }, durationMs);
  }

  function armPanelPreEnter() {
    const panel = $('mainPanel');
    clearTimeout(panelEnterTimer);
    clearTimeout(collapseExitTimer);
    if (panelEnterRaf) {
      cancelAnimationFrame(panelEnterRaf);
      panelEnterRaf = null;
    }
    activeCollapseSeq = null;
    if (!panel) return;
    panel.classList.remove('is-collapsing', 'panel-enter-active');
    panel.classList.add('panel-pre-enter');
  }

  function playPanelEnter() {
    const panel = $('mainPanel');
    if (!panel) return;
    armPanelPreEnter();
    markShellAnimating(260);

    // Double requestAnimationFrame ensures WebView2 finishes new-size layout & rasterization first
    panelEnterRaf = requestAnimationFrame(() => {
      panelEnterRaf = requestAnimationFrame(() => {
        panelEnterRaf = null;
        if (panel.classList.contains('is-collapsing')) {
          panel.classList.remove('panel-pre-enter');
          return;
        }
        panel.classList.remove('panel-pre-enter');
        panel.classList.add('panel-enter-active');
        let finished = false;
        const done = (e) => {
          if (e && (e.target !== panel || e.propertyName !== 'transform')) return;
          if (finished) return;
          finished = true;
          clearTimeout(panelEnterTimer);
          panel.removeEventListener('transitionend', done);
          panel.classList.remove('panel-enter-active');
        };
        panel.addEventListener('transitionend', done);
        panelEnterTimer = setTimeout(() => done(null), 290);
      });
    });
  }

  function playEdgePillEnter() {
    const pill = $('edgeLinePill');
    if (!pill) return;
    clearTimeout(edgePillTimer);
    pill.classList.remove('pill-enter');
    requestAnimationFrame(() => {
      pill.classList.add('pill-enter');
      const done = () => {
        clearTimeout(edgePillTimer);
        pill.classList.remove('pill-enter');
      };
      pill.addEventListener('animationend', done, { once: true });
      edgePillTimer = setTimeout(done, 220);
    });
  }

  function startPanelCollapseExit(seq) {
    const panel = $('mainPanel');
    if (!panel) {
      postHost('collapseReady', { seq });
      return;
    }
    clearTimeout(collapseExitTimer);
    clearTimeout(panelEnterTimer);
    if (panelEnterRaf) {
      cancelAnimationFrame(panelEnterRaf);
      panelEnterRaf = null;
    }
    activeCollapseSeq = seq;
    markShellAnimating(260);
    panel.classList.remove('panel-pre-enter', 'panel-enter-active', 'is-collapsing');
    panel.classList.add('is-collapsing');

    let finished = false;
    const finish = () => {
      if (finished || activeCollapseSeq !== seq) return;
      finished = true;
      clearTimeout(collapseExitTimer);
      activeCollapseSeq = null;
      postHost('collapseReady', { seq });
    };
    panel.addEventListener('animationend', finish, { once: true });
    collapseExitTimer = setTimeout(finish, 185);
  }

  function cancelPanelCollapseExit(notifyHost) {
    const hadPending = activeCollapseSeq !== null;
    clearTimeout(collapseExitTimer);
    if (panelEnterRaf) {
      cancelAnimationFrame(panelEnterRaf);
      panelEnterRaf = null;
    }
    activeCollapseSeq = null;
    const panel = $('mainPanel');
    if (panel) {
      panel.classList.remove('is-collapsing', 'panel-pre-enter', 'panel-enter-active');
    }
    if (notifyHost && hadPending) {
      postHost('cancelCollapse');
    }
    if (hadPending) {
      playPanelEnter();
    }
  }

  function triggerSectionsSwap(elements) {
    const targets = (elements || []).filter(el => el && !el.classList.contains('hidden'));
    if (targets.length === 0) return;
    if (swapRaf) {
      cancelAnimationFrame(swapRaf);
      swapRaf = null;
    }
    targets.forEach(el => el.classList.remove('content-swap-in'));
    swapRaf = requestAnimationFrame(() => {
      swapRaf = null;
      targets.forEach(el => {
        if (el.classList.contains('hidden')) return;
        el.classList.add('content-swap-in');
        const done = () => el.classList.remove('content-swap-in');
        el.addEventListener('animationend', done, { once: true });
        setTimeout(done, 220);
      });
    });
  }

  function setCollapsibleCard(containerId, innerCardClass, innerHtml, onMounted) {
    const container = $(containerId);
    if (!container) return;

    const prevTimer = chartClearTimers.get(containerId);
    if (prevTimer) {
      clearTimeout(prevTimer);
      chartClearTimers.delete(containerId);
    }
    const prevRaf = chartOpenRafs.get(containerId);
    if (prevRaf) {
      cancelAnimationFrame(prevRaf);
      chartOpenRafs.delete(containerId);
    }

    if (!innerHtml) {
      if (container.classList.contains('is-open')) {
        markShellAnimating(260);
        container.classList.remove('is-open');
        const t = setTimeout(() => {
          chartClearTimers.delete(containerId);
          if (!container.classList.contains('is-open')) {
            container.innerHTML = '';
          }
        }, 240);
        chartClearTimers.set(containerId, t);
      } else {
        container.innerHTML = '';
      }
      return;
    }

    container.innerHTML = `<div class="chart-collapse-inner"><div class="${innerCardClass}">${innerHtml}</div></div>`;
    if (typeof onMounted === 'function') onMounted();

    if (!container.classList.contains('is-open')) {
      markShellAnimating(260);
      const raf = requestAnimationFrame(() => {
        chartOpenRafs.delete(containerId);
        container.classList.add('is-open');
      });
      chartOpenRafs.set(containerId, raf);
    }
  }

  function openModal(id) {
    const el = $(id);
    if (!el) return;
    const prevTimer = modalCloseTimers.get(id);
    if (prevTimer) {
      clearTimeout(prevTimer);
      modalCloseTimers.delete(id);
    }
    markShellAnimating(260);
    el.classList.remove('is-closing', 'hidden');
  }

  function closeModal(id, afterClosed) {
    const el = $(id);
    if (!el || el.classList.contains('hidden')) return;
    if (el.classList.contains('is-closing')) return;
    markShellAnimating(260);
    el.classList.add('is-closing');
    let finished = false;
    const finish = () => {
      if (finished) return;
      finished = true;
      const prevTimer = modalCloseTimers.get(id);
      if (prevTimer) {
        clearTimeout(prevTimer);
        modalCloseTimers.delete(id);
      }
      if (!el.classList.contains('is-closing')) return;
      el.classList.remove('is-closing');
      el.classList.add('hidden');
      if (typeof afterClosed === 'function') afterClosed();
    };
    el.addEventListener('animationend', (e) => {
      if (e.target === el) finish();
    }, { once: true });
    modalCloseTimers.set(id, setTimeout(finish, 155));
  }

  function showToast(msg) {
    const el = $('toast');
    el.textContent = msg;
    el.classList.remove('hidden');
    clearTimeout(toastTimer);
    const delay = String(msg || '').length > 26 ? 4500 : 2400;
    toastTimer = setTimeout(() => el.classList.add('hidden'), delay);
  }

  function formatDuration(sec) {
    const s = Math.max(0, Math.floor(sec || 0));
    if (s < 60) return `${s}s`;
    const mins = Math.floor(s / 60);
    if (mins < 60) return `${mins}m`;
    const hrs = s / 3600;
    return hrs >= 10 ? `${Math.round(hrs)}h` : `${hrs.toFixed(1)}h`;
  }

  function formatSalesZhParts(units) {
    const n = Number(units || 0);
    if (n >= 100000000) return { val: (n / 100000000).toFixed(2), unit: '亿' };
    if (n >= 10000000) return { val: Math.round(n / 10000).toLocaleString('en-US'), unit: '万' };
    if (n >= 1000000) return { val: Math.round(n / 10000).toLocaleString('en-US'), unit: '万' };
    if (n >= 10000) return { val: String(Math.round(n / 10000)), unit: '万' };
    return { val: Math.round(n).toLocaleString('en-US'), unit: '' };
  }

  function formatSalesZh(units) {
    const p = formatSalesZhParts(units);
    return `${p.val} ${p.unit}`.trim();
  }

  function formatWeeklyUnitsZhParts(units) {
    const n = Number(units || 0);
    if (n >= 10000) {
      const wan = n / 10000;
      return { val: wan >= 100 ? wan.toFixed(1).replace(/\.0$/, '') : wan.toFixed(1), unit: '万' };
    }
    return { val: Math.round(n).toLocaleString('en-US'), unit: '' };
  }

  const PLAY_SVG = `<svg viewBox="0 0 24 24" fill="currentColor"><path d="M8 5.14v13.72a1 1 0 0 0 1.52.85l11.02-6.86a1 1 0 0 0 0-1.7L9.52 4.29A1 1 0 0 0 8 5.14z"/></svg>`;
  const PAUSE_SVG = `<svg viewBox="0 0 24 24" fill="currentColor"><rect x="6" y="4.5" width="4.5" height="15" rx="1.4"/><rect x="13.5" y="4.5" width="4.5" height="15" rx="1.4"/></svg>`;

  function formatTrackTime(sec) {
    const s = Math.max(0, Math.floor(sec || 0));
    const m = Math.floor(s / 60);
    const r = s % 60;
    return `${m}:${r < 10 ? '0' : ''}${r}`;
  }

  function formatStarsSvg(score) {
    const clamped = Math.max(0, Math.min(5, score));
    const full = Math.floor(clamped);
    const half = clamped - full >= 0.45 ? 1 : 0;
    const empty = Math.max(0, 5 - full - half);
    const starPath = 'M12 2.2l2.92 6.08 6.68.92-4.86 4.68 1.18 6.64L12 17.34l-5.92 3.18 1.18-6.64-4.86-4.68 6.68-.92z';
    const fullSvg = `<svg class="star-svg" viewBox="0 0 24 24" fill="currentColor"><path d="${starPath}"/></svg>`;
    const halfSvg = `<svg class="star-svg" viewBox="0 0 24 24"><path d="${starPath}" fill="var(--fill)"/><path d="M12 2.2v15.14l-5.92 3.18 1.18-6.64-4.86-4.68 6.68-.92z" fill="currentColor"/></svg>`;
    const emptySvg = `<svg class="star-svg empty" viewBox="0 0 24 24" fill="currentColor"><path d="${starPath}"/></svg>`;
    return fullSvg.repeat(full) + (half ? halfSvg : '') + emptySvg.repeat(empty);
  }

  function formatStreamsZhParts(units) {
    const n = Number(units || 0);
    if (n >= 100000000) {
      const yi = n / 100000000;
      return { val: yi >= 100 ? yi.toFixed(1) : yi.toFixed(2).replace(/0$/, '').replace(/\.$/, ''), unit: '亿' };
    }
    if (n >= 10000) {
      const wan = n / 10000;
      return { val: wan >= 100 ? wan.toFixed(1).replace(/\.0$/, '') : wan.toFixed(1), unit: '万' };
    }
    return { val: Math.round(n).toLocaleString('en-US'), unit: '' };
  }

  function formatStreamsZh(units) {
    const p = formatStreamsZhParts(units);
    return `${p.val}${p.unit ? ' ' + p.unit : ''}`.trim();
  }

  function getActiveModel() {
    if (demoMode) {
      const d = DEMO_ALBUMS[demoIndex];
      return {
        nowPlaying: d.nowPlaying,
        critics: d.critics,
        liveMetrics: d.liveMetrics || null,
        trackAccolades: d.trackAccolades || null,
        isLoadingCritics: false,
        stats: d.stats,
        albumRating: d.albumRating,
        trackRating: d.trackRating
      };
    }
    return appState;
  }

  function rgbToHsl(r, g, b) {
    const rn = r / 255, gn = g / 255, bn = b / 255;
    const max = Math.max(rn, gn, bn), min = Math.min(rn, gn, bn);
    const l = (max + min) / 2;
    let h = 0, s = 0;
    if (max !== min) {
      const d = max - min;
      s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
      switch (max) {
        case rn: h = (gn - bn) / d + (gn < bn ? 6 : 0); break;
        case gn: h = (bn - rn) / d + 2; break;
        case bn: h = (rn - gn) / d + 4; break;
      }
      h *= 60;
    }
    return { h, s, l };
  }

  function resetAlbumTint() {
    const root = document.documentElement;
    root.style.setProperty('--album-h', '220');
    root.style.setProperty('--album-s', '0%');
    root.style.setProperty('--accent-1', '112, 118, 132');
    root.style.setProperty('--accent-2', '72, 78, 92');
    root.style.setProperty('--accent-3', '48, 52, 62');
  }

  function applyPalette(rgbTriples) {
    const root = document.documentElement;
    if (!rgbTriples || rgbTriples.length === 0) {
      resetAlbumTint();
      return;
    }
    const c1 = rgbTriples[0];
    const c2 = rgbTriples[1] || c1;
    const c3 = rgbTriples[2] || c2;
    root.style.setProperty('--accent-1', c1.join(', '));
    root.style.setProperty('--accent-2', c2.join(', '));
    root.style.setProperty('--accent-3', c3.join(', '));

    const hsl = rgbToHsl(c1[0], c1[1], c1[2]);
    if (hsl.s < 0.12) {
      root.style.setProperty('--album-s', '0%');
    } else {
      const clampedS = Math.round(Math.max(52, Math.min(82, hsl.s * 100)));
      root.style.setProperty('--album-h', String(Math.round(hsl.h)));
      root.style.setProperty('--album-s', `${clampedS}%`);
    }
  }

  function buildAmbientDataUrl(imgEl) {
    try {
      if (!ambientCanvas) {
        ambientCanvas = document.createElement('canvas');
        ambientCanvas.width = 64;
        ambientCanvas.height = 64;
      }
      const ctx = ambientCanvas.getContext('2d');
      if (!ctx) return null;
      ctx.clearRect(0, 0, 64, 64);
      ctx.filter = 'blur(2px)';
      ctx.drawImage(imgEl, -4, -4, 72, 72);
      ctx.filter = 'none';
      return ambientCanvas.toDataURL('image/jpeg', 0.72);
    } catch {
      return null;
    }
  }

  function crossfadeBackdrop(bgUrl, key) {
    if (key === lastBackdropKey) return;
    lastBackdropKey = key;

    const a = $('artBackdropA');
    const b = $('artBackdropB');
    if (!a || !b) return;

    const nextSlot = activeBackdropSlot === 'a' ? 'b' : 'a';
    const nextEl = nextSlot === 'a' ? a : b;
    const prevEl = nextSlot === 'a' ? b : a;
    nextEl.style.backgroundImage = bgUrl ? `url("${bgUrl}")` : '';
    activeBackdropSlot = nextSlot;

    requestAnimationFrame(() => {
      if (activeBackdropSlot !== nextSlot) return;
      nextEl.classList.add('is-active');
      prevEl.classList.remove('is-active');
    });
  }

  function extractColorsFromImage(imgEl, srcKey) {
    if (!srcKey || srcKey === lastExtractedCover) return;
    lastExtractedCover = srcKey;

    try {
      const canvas = $('colorCanvas');
      const ctx = canvas.getContext('2d', { willReadFrequently: true });
      ctx.drawImage(imgEl, 0, 0, 24, 24);
      const data = ctx.getImageData(0, 0, 24, 24).data;

      // 12-hue-bucket (30° each) weighted histogram prevents tiny bright stickers from hijacking the primary color
      const bins = Array.from({ length: 12 }, () => ({ w: 0, r: 0, g: 0, b: 0 }));
      let totalSamples = 0;
      let colorfulSamples = 0;

      for (let i = 0; i < data.length; i += 4) {
        const a = data[i + 3];
        if (a < 180) continue;
        const r = data[i], g = data[i + 1], b = data[i + 2];
        const luma = 0.299 * r + 0.587 * g + 0.114 * b;
        if (luma < 14 || luma > 236) continue;
        totalSamples++;

        const { h, s } = rgbToHsl(r, g, b);
        if (s < 0.14) continue;
        colorfulSamples++;

        const midBoost = 1 - Math.abs(luma - 130) / 145;
        const weight = (s * 2.4 + 0.15) * Math.max(0.25, midBoost);
        const idx = Math.floor(((h % 360) + 360) % 360 / 30) % 12;
        bins[idx].w += weight;
        bins[idx].r += r * weight;
        bins[idx].g += g * weight;
        bins[idx].b += b * weight;
      }

      if (totalSamples === 0 || colorfulSamples / totalSamples < 0.08) {
        resetAlbumTint();
        return;
      }

      const ranked = bins
        .map((b, idx) => ({ ...b, idx }))
        .filter(b => b.w > 0)
        .sort((a, b) => b.w - a.w);

      if (ranked.length === 0) {
        resetAlbumTint();
        return;
      }

      const toRgb = (bin) => [
        Math.round(bin.r / bin.w),
        Math.round(bin.g / bin.w),
        Math.round(bin.b / bin.w)
      ];

      const p1 = ranked[0];
      const p2 = ranked.find(b => b !== p1 && Math.min(Math.abs(b.idx - p1.idx), 12 - Math.abs(b.idx - p1.idx)) >= 2) || p1;
      const p3 = ranked.find(b => b !== p1 && b !== p2) || p2;

      applyPalette([toRgb(p1), toRgb(p2), toRgb(p3)]);
    } catch {
      // Cross-origin fallback silently ignored
    }
  }

  function render() {
    const settings = appState.settings || {};
    const th = { ...DEFAULT_THRESHOLDS, ...(settings.thresholds || {}) };
    document.body.dataset.theme = settings.theme === 'light'
      ? 'light'
      : settings.theme === 'immersive'
        ? 'immersive'
        : 'dark';

    const shell = $('appShell');
    shell.classList.toggle('is-collapsed', Boolean(appState.dock && appState.dock.isCollapsed));
    shell.classList.toggle('dock-left', settings.dockSide === 'left');
    const snapBtn = $('btnSnapDock');
    if (snapBtn) {
      snapBtn.classList.toggle('hidden', settings.dockSide !== 'floating');
    }
    const pinBtn = $('btnPinOpen');
    if (pinBtn) {
      const showPin = Boolean(appState.dock && appState.dock.isHoverPeek && settings.dockSide !== 'floating');
      pinBtn.classList.toggle('hidden', !showPin);
    }

    const model = getActiveModel();
    const np = model.nowPlaying || {};
    const connected = Boolean(np.isConnected);

    // Status pill & collapsed edge line state (calm Apple dot)
    const dot = $('statusDot');
    const lbl = $('statusLabel');
    const strip = $('collapsedStrip');
    dot.classList.remove('playing', 'paused');
    const activePlay = demoMode || (connected && np.isPlaying);
    if (strip) strip.classList.toggle('is-playing', activePlay);
    if (demoMode) {
      dot.classList.add('playing');
      lbl.textContent = '预览模式';
    } else if (!connected) {
      lbl.textContent = '等待播放';
    } else if (np.isPlaying) {
      dot.classList.add('playing');
      lbl.textContent = '正在聆听';
    } else {
      dot.classList.add('paused');
      lbl.textContent = '已暂停';
    }

    $('emptyView').classList.toggle('hidden', connected);
    $('activeView').classList.toggle('hidden', !connected);
    $('demoBanner').classList.toggle('hidden', !demoMode);

    if (!connected) {
      crossfadeBackdrop('', '__idle__');
      lastExtractedCover = '';
      lastAnimatedAlbumKey = '';
      lastAnimatedTrackKey = '';
      resetAlbumTint();
      return;
    }

    // Hero info
    $('trackTitle').textContent = np.title || '未知曲目';
    $('trackArtist').textContent = np.artist || '未知艺人';
    $('trackAlbum').textContent = np.album || '单曲';

    const yr = np.releaseYear || (model.critics && model.critics.releaseYear);
    if (yr) {
      $('trackYear').textContent = yr;
      $('trackYear').classList.remove('hidden');
    } else {
      $('trackYear').classList.add('hidden');
    }

    $('btnPlayPause').innerHTML = np.isPlaying ? PAUSE_SVG : PLAY_SVG;
    updateProgressBar(np.positionSeconds || 0, np.durationSeconds || 0);

    const coverSrc = np.artworkDataUrl || np.artworkRemoteUrl || '';
    const coverImg = $('coverImg');
    if (coverSrc) {
      if (coverImg.dataset.srcKey !== coverSrc) {
        coverImg.dataset.srcKey = coverSrc;
        coverImg.onload = () => {
          coverImg.classList.remove('hidden');
          $('coverPlaceholder').classList.add('hidden');
          const ambientUrl = buildAmbientDataUrl(coverImg) || coverSrc;
          crossfadeBackdrop(ambientUrl, coverSrc);
          if (demoMode && DEMO_ALBUMS[demoIndex].palette) {
            lastExtractedCover = coverSrc;
            applyPalette(DEMO_ALBUMS[demoIndex].palette);
          } else if (coverSrc.startsWith('data:')) {
            extractColorsFromImage(coverImg, coverSrc);
          }
        };
        coverImg.onerror = () => {
          coverImg.classList.add('hidden');
          $('coverPlaceholder').classList.remove('hidden');
          crossfadeBackdrop('', '__none__');
        };
        coverImg.src = coverSrc;
      }
    } else {
      coverImg.dataset.srcKey = '';
      coverImg.removeAttribute('src');
      coverImg.classList.add('hidden');
      $('coverPlaceholder').classList.remove('hidden');
      crossfadeBackdrop('', '__none__');
      if (demoMode && DEMO_ALBUMS[demoIndex].palette) {
        applyPalette(DEMO_ALBUMS[demoIndex].palette);
      }
    }

    renderGenreLine(model.critics, np, settings);
    renderCritics(model.critics, model.isLoadingCritics, th, model.liveMetrics, model.trackAccolades, settings, np);
    renderMyRating(model);
    renderStats(model.stats, np.albumTrackCount);
  }

  function renderGenreLine(c, np, settings) {
    const el = $('genreLine');
    if (!el) return;
    if (settings && settings.showAlbumGenres === false) {
      el.classList.add('hidden');
      el.innerHTML = '';
      el.removeAttribute('title');
      return;
    }

    const primary = ((c && c.primaryGenre) || (np && np.genre) || '').trim();
    const allSubs = (c && Array.isArray(c.subgenres))
      ? c.subgenres.map(x => String(x || '').trim()).filter(Boolean)
      : [];
    const shownSubs = allSubs.slice(0, 4);

    if (!primary && shownSubs.length === 0) {
      el.classList.add('hidden');
      el.innerHTML = '';
      el.removeAttribute('title');
      return;
    }

    const parts = [];
    if (primary) {
      parts.push(`<span class="genre-primary">${escapeHtml(primary)}</span>`);
    }
    if (primary && shownSubs.length > 0) {
      parts.push('<span class="genre-sep">–</span>');
    }
    if (shownSubs.length > 0) {
      parts.push(
        shownSubs
          .map(sub => `<span class="genre-sub-item">${escapeHtml(sub)}</span>`)
          .join('<span class="genre-dot">·</span>')
      );
    }
    el.innerHTML = parts.join('');
    el.title = primary
      ? (allSubs.length > 0 ? `${primary} – ${allSubs.join(' · ')}` : primary)
      : allSubs.join(' · ');
    el.classList.remove('hidden');
  }

  function renderBb200Chart(run) {
    if (!bb200ChartExpanded || !run || !Array.isArray(run.points) || run.points.length < 2) {
      setCollapsibleCard('bb200ChartCard', 'bb200-chart-card', null);
      return;
    }

    const pts = run.points;
    const W = 312, H = 104, padL = 24, padR = 6, padT = 10, padB = 10;
    const plotW = W - padL - padR;
    const plotH = H - padT - padB;
    const maxRankRaw = Math.max(...pts.map(p => p.rank));
    const yMax = maxRankRaw <= 20 ? 20 : maxRankRaw <= 50 ? 50 : maxRankRaw <= 100 ? 100 : 200;
    const yMid = Math.round(yMax / 2);

    const xOf = (i) => padL + (i / Math.max(1, pts.length - 1)) * plotW;
    const yOf = (rank) => {
      const clamped = Math.max(1, Math.min(yMax, rank));
      return padT + ((clamped - 1) / Math.max(1, yMax - 1)) * plotH;
    };

    const coords = pts.map((p, i) => ({ x: xOf(i), y: yOf(p.rank), date: p.date, rank: p.rank }));
    const linePath = coords.map((c, i) => `${i === 0 ? 'M' : 'L'}${c.x.toFixed(1)},${c.y.toFixed(1)}`).join(' ');
    const areaPath = `${linePath} L${coords[coords.length - 1].x.toFixed(1)},${(padT + plotH).toFixed(1)} L${coords[0].x.toFixed(1)},${(padT + plotH).toFixed(1)} Z`;

    let peakPt = coords[0];
    for (const c of coords) {
      if (c.rank < peakPt.rank) peakPt = c;
    }

    const defaultReadout = `峰值 #${run.peak} · ${peakPt.date}`;
    const yLines = [1, yMid, yMax].map((r) => {
      const yy = yOf(r).toFixed(1);
      return `<line class="bb200-grid-line" x1="${padL}" y1="${yy}" x2="${W - padR}" y2="${yy}"/><text class="bb200-axis-lbl" x="${padL - 5}" y="${(Number(yy) + 3.2).toFixed(1)}" text-anchor="end">${r}</text>`;
    }).join('');

    const statsItems = [
      `<strong>#${run.debutRank || pts[0].rank}</strong><span>空降位次</span>`,
      `<strong>${run.weeksInTop10 || 0} 周</strong><span>Top 10</span>`,
      `<strong>${run.totalWeeks || pts.length} 周</strong><span>总在榜</span>`
    ];
    if (run.weeksAtNo1 > 0) {
      statsItems.push(`<strong>${run.weeksAtNo1} 周</strong><span>冠军周数</span>`);
    }

    const html = `
      <div class="bb200-head">
        <span class="bb200-title">Billboard 200 走势</span>
        <span class="bb200-readout" id="bb200HoverReadout">${escapeHtml(defaultReadout)}</span>
      </div>
      <div class="bb200-svg-wrap">
        <svg class="bb200-svg" viewBox="0 0 ${W} ${H}" id="bb200Svg" role="img" aria-label="Billboard 200 weekly chart run">
          <defs>
            <linearGradient id="bb200AreaGrad" x1="0" y1="0" x2="0" y2="1">
              <stop offset="0%" style="stop-color:var(--album-bar);stop-opacity:0.16"/>
              <stop offset="100%" style="stop-color:var(--album-bar);stop-opacity:0"/>
            </linearGradient>
          </defs>
          ${yLines}
          <path d="${areaPath}" fill="url(#bb200AreaGrad)"/>
          <path class="bb200-curve" d="${linePath}"/>
          <circle class="bb200-dot-peak" cx="${peakPt.x.toFixed(1)}" cy="${peakPt.y.toFixed(1)}" r="2.8"/>
          <line class="bb200-crosshair hidden" id="bb200Crosshair" x1="0" y1="${padT}" x2="0" y2="${padT + plotH}"/>
          <circle class="bb200-dot-active hidden" id="bb200ActiveDot" cx="0" cy="0" r="3.4"/>
        </svg>
      </div>
      <div class="bb200-dates">
        <span>${escapeHtml(run.debutDate || pts[0].date)}</span>
        <span>${escapeHtml(run.lastDate || pts[pts.length - 1].date)}</span>
      </div>
      <div class="bb200-stats">
        ${statsItems.map(h => `<div class="bb200-stat-item">${h}</div>`).join('')}
      </div>`;

    setCollapsibleCard('bb200ChartCard', 'bb200-chart-card', html, () => {
      const svg = $('bb200Svg');
      const readout = $('bb200HoverReadout');
      const crosshair = $('bb200Crosshair');
      const activeDot = $('bb200ActiveDot');
      if (svg && readout && crosshair && activeDot) {
        const updateAt = (clientX) => {
          const rect = svg.getBoundingClientRect();
          if (rect.width <= 0) return;
          const svgX = ((clientX - rect.left) / rect.width) * W;
          let nearest = coords[0];
          let bestDist = Infinity;
          for (const c of coords) {
            const d = Math.abs(c.x - svgX);
            if (d < bestDist) { bestDist = d; nearest = c; }
          }
          crosshair.setAttribute('x1', nearest.x.toFixed(1));
          crosshair.setAttribute('x2', nearest.x.toFixed(1));
          crosshair.classList.remove('hidden');
          activeDot.setAttribute('cx', nearest.x.toFixed(1));
          activeDot.setAttribute('cy', nearest.y.toFixed(1));
          activeDot.classList.remove('hidden');
          readout.textContent = `#${nearest.rank} · ${nearest.date}`;
        };
        const reset = () => {
          crosshair.classList.add('hidden');
          activeDot.classList.add('hidden');
          readout.textContent = defaultReadout;
        };
        svg.addEventListener('mousemove', (e) => updateAt(e.clientX));
        svg.addEventListener('mouseleave', reset);
        svg.addEventListener('touchmove', (e) => {
          if (e.touches && e.touches[0]) updateAt(e.touches[0].clientX);
        }, { passive: true });
        svg.addEventListener('touchend', reset);
      }
    });
  }

  function buildYearEndChartSpec(kind, c, ta) {
    if (!kind) return null;
    if (kind === 'bb200ye' && c && Array.isArray(c.bb200YearEndRanks) && c.bb200YearEndRanks.length >= 2) {
      const pts = [...c.bb200YearEndRanks]
        .sort((a, b) => a.year - b.year)
        .map(x => ({ year: x.year, rank: x.rank, extra: '' }));
      return { title: 'Billboard 200 年终走势', pts, maxScale: 200 };
    }
    if (kind === 'hot100ye' && ta && Array.isArray(ta.hot100YearEndRanks) && ta.hot100YearEndRanks.length >= 2) {
      const pts = [...ta.hot100YearEndRanks]
        .sort((a, b) => a.year - b.year)
        .map(x => ({ year: x.year, rank: x.rank, extra: '' }));
      return { title: 'Hot 100 年终走势', pts, maxScale: 100 };
    }
    if (kind === 'ifpiAlbum' && c && Array.isArray(c.ifpiAlbumRanks)) {
      const allFmt = c.ifpiAlbumRanks.filter(x => x.chart !== 'album_sales');
      const pool = allFmt.length >= 2 ? allFmt : c.ifpiAlbumRanks;
      const byYearMap = new Map();
      pool.forEach(x => {
        const prev = byYearMap.get(x.year);
        if (!prev || x.rank < prev.rank) byYearMap.set(x.year, x);
      });
      const pts = [...byYearMap.values()]
        .sort((a, b) => a.year - b.year)
        .map(x => ({ year: x.year, rank: x.rank, extra: x.units || '' }));
      if (pts.length >= 2) {
        return { title: 'IFPI 全球专辑年榜走势', pts, maxScale: 20 };
      }
    }
    if (kind === 'ifpiSingle' && ta && Array.isArray(ta.ifpiSingleRanks) && ta.ifpiSingleRanks.length >= 2) {
      const pts = [...ta.ifpiSingleRanks]
        .sort((a, b) => a.year - b.year)
        .map(x => ({ year: x.year, rank: x.rank, extra: x.units || '' }));
      return { title: 'IFPI 全球单曲年榜走势', pts, maxScale: 20 };
    }
    if (kind === 'melonYe' && ta && ta.isKoreanTrack && Array.isArray(ta.melonYearEndRanks) && ta.melonYearEndRanks.length >= 2) {
      const pts = [...ta.melonYearEndRanks]
        .sort((a, b) => a.year - b.year)
        .map(x => ({ year: x.year, rank: x.rank, extra: '' }));
      return { title: 'Melon 年终榜走势', pts, maxScale: 100 };
    }
    if (kind === 'bbJapanYe' && ta && ta.isJapaneseTrack && Array.isArray(ta.bbJapanYearEndRanks) && ta.bbJapanYearEndRanks.length >= 2) {
      const pts = [...ta.bbJapanYearEndRanks]
        .sort((a, b) => a.year - b.year)
        .map(x => ({ year: x.year, rank: x.rank, extra: '' }));
      return { title: 'Billboard Japan 年终走势', pts, maxScale: 100 };
    }
    return null;
  }

  function renderYearEndRankChart(c, ta, cardId = 'yearEndChartCard', kindOverride = undefined) {
    const targetKind = kindOverride !== undefined ? kindOverride : activeYearEndChart;
    const spec = buildYearEndChartSpec(targetKind, c, ta);
    if (!spec || spec.pts.length < 2) {
      setCollapsibleCard(cardId, 'bb200-chart-card', null);
      return;
    }

    const prefix = cardId === 'singleYearEndChartCard' ? 'syeChart' : 'yeChart';
    const pts = spec.pts;
    const W = 312, H = 104, padL = 24, padR = 10, padT = 10, padB = 10;
    const plotW = W - padL - padR;
    const plotH = H - padT - padB;
    const maxRankRaw = Math.max(...pts.map(p => p.rank));
    const yMax = spec.maxScale <= 20
      ? (maxRankRaw <= 10 ? 10 : 20)
      : (maxRankRaw <= 20 ? 20 : maxRankRaw <= 50 ? 50 : maxRankRaw <= 100 ? 100 : 200);
    const yMid = Math.round(yMax / 2);

    const xOf = (i) => padL + (i / Math.max(1, pts.length - 1)) * plotW;
    const yOf = (rank) => {
      const clamped = Math.max(1, Math.min(yMax, rank));
      return padT + ((clamped - 1) / Math.max(1, yMax - 1)) * plotH;
    };

    const coords = pts.map((p, i) => ({ x: xOf(i), y: yOf(p.rank), year: p.year, rank: p.rank, extra: p.extra }));
    const linePath = coords.map((pt, i) => `${i === 0 ? 'M' : 'L'}${pt.x.toFixed(1)},${pt.y.toFixed(1)}`).join(' ');
    const areaPath = `${linePath} L${coords[coords.length - 1].x.toFixed(1)},${(padT + plotH).toFixed(1)} L${coords[0].x.toFixed(1)},${(padT + plotH).toFixed(1)} Z`;

    let peakPt = coords[0];
    for (const pt of coords) {
      if (pt.rank < peakPt.rank) peakPt = pt;
    }
    const latestPt = coords[coords.length - 1];

    const fmtReadout = (pt) => `#${pt.rank} · ${pt.year}年${pt.extra ? ` · ${pt.extra}` : ''}`;
    const defaultReadout = `最佳 ${fmtReadout(peakPt)}`;

    const yLines = [1, yMid, yMax].map((r) => {
      const yy = yOf(r).toFixed(1);
      return `<line class="bb200-grid-line" x1="${padL}" y1="${yy}" x2="${W - padR}" y2="${yy}"/><text class="bb200-axis-lbl" x="${padL - 5}" y="${(Number(yy) + 3.2).toFixed(1)}" text-anchor="end">${r}</text>`;
    }).join('');

    const yearDots = coords.map((pt) => {
      const isPeak = pt === peakPt;
      return `<circle class="bb200-dot-peak" cx="${pt.x.toFixed(1)}" cy="${pt.y.toFixed(1)}" r="${isPeak ? '3.1' : '2.1'}" opacity="${isPeak ? '1' : '0.68'}"/>`;
    }).join('');

    const statsItems = [
      `<strong>#${peakPt.rank}</strong><span>最佳 (${peakPt.year})</span>`,
      `<strong>${pts.length} 年</strong><span>上榜年数</span>`,
      `<strong>#${latestPt.rank}</strong><span>最新 (${latestPt.year})</span>`
    ];

    const html = `
      <div class="bb200-head">
        <span class="bb200-title">${escapeHtml(spec.title)}</span>
        <span class="bb200-readout" id="${prefix}HoverReadout">${escapeHtml(defaultReadout)}</span>
      </div>
      <div class="bb200-svg-wrap">
        <svg class="bb200-svg" viewBox="0 0 ${W} ${H}" id="${prefix}Svg" role="img" aria-label="${escapeHtml(spec.title)}">
          <defs>
            <linearGradient id="${prefix}AreaGrad" x1="0" y1="0" x2="0" y2="1">
              <stop offset="0%" style="stop-color:var(--album-bar);stop-opacity:0.16"/>
              <stop offset="100%" style="stop-color:var(--album-bar);stop-opacity:0"/>
            </linearGradient>
          </defs>
          ${yLines}
          <path d="${areaPath}" fill="url(#${prefix}AreaGrad)"/>
          <path class="bb200-curve" d="${linePath}"/>
          ${yearDots}
          <line class="bb200-crosshair hidden" id="${prefix}Crosshair" x1="0" y1="${padT}" x2="0" y2="${padT + plotH}"/>
          <circle class="bb200-dot-active hidden" id="${prefix}ActiveDot" cx="0" cy="0" r="3.6"/>
        </svg>
      </div>
      <div class="bb200-dates">
        <span>${pts[0].year}</span>
        <span>${pts[pts.length - 1].year}</span>
      </div>
      <div class="bb200-stats">
        ${statsItems.map(h => `<div class="bb200-stat-item">${h}</div>`).join('')}
      </div>`;

    setCollapsibleCard(cardId, 'bb200-chart-card', html, () => {
      const svg = $(`${prefix}Svg`);
      const readout = $(`${prefix}HoverReadout`);
      const crosshair = $(`${prefix}Crosshair`);
      const activeDot = $(`${prefix}ActiveDot`);
      if (svg && readout && crosshair && activeDot) {
        const updateAt = (clientX) => {
          const rect = svg.getBoundingClientRect();
          if (rect.width <= 0) return;
          const svgX = ((clientX - rect.left) / rect.width) * W;
          let nearest = coords[0];
          let bestDist = Infinity;
          for (const pt of coords) {
            const d = Math.abs(pt.x - svgX);
            if (d < bestDist) { bestDist = d; nearest = pt; }
          }
          crosshair.setAttribute('x1', nearest.x.toFixed(1));
          crosshair.setAttribute('x2', nearest.x.toFixed(1));
          crosshair.classList.remove('hidden');
          activeDot.setAttribute('cx', nearest.x.toFixed(1));
          activeDot.setAttribute('cy', nearest.y.toFixed(1));
          activeDot.classList.remove('hidden');
          readout.textContent = fmtReadout(nearest);
        };
        const reset = () => {
          crosshair.classList.add('hidden');
          activeDot.classList.add('hidden');
          readout.textContent = defaultReadout;
        };
        svg.addEventListener('mousemove', (e) => updateAt(e.clientX));
        svg.addEventListener('mouseleave', reset);
        svg.addEventListener('touchmove', (e) => {
          if (e.touches && e.touches[0]) updateAt(e.touches[0].clientX);
        }, { passive: true });
        svg.addEventListener('touchend', reset);
      }
    });
  }

  function renderSingleTrajectoryChart(ta, lm) {
    const card = $('singleTrajectoryCard');
    if (!card) return;

    let title = '';
    let pts = [];
    let yCap = 100;
    let peak = 0;
    let debutDate = '';
    let lastDate = '';
    let statsItems = [];
    let streamUnitLabel = ''; // '' | 'daily' | 'weekly'

    if (activeSingleChart === 'hot100' && ta && ta.hot100Run && Array.isArray(ta.hot100Run.points) && ta.hot100Run.points.length >= 2) {
      const run = ta.hot100Run;
      title = 'Billboard Hot 100 周榜走势';
      pts = run.points;
      yCap = 100;
      peak = run.peak;
      debutDate = run.debutDate || pts[0].date;
      lastDate = run.lastDate || pts[pts.length - 1].date;
      statsItems = [
        `<strong>#${run.debutRank || pts[0].rank}</strong><span>空降位次</span>`,
        `<strong>${run.weeksInTop10 || 0} 周</strong><span>Top 10</span>`,
        `<strong>${run.totalWeeks || pts.length} 周</strong><span>总在榜</span>`
      ];
      if (run.weeksAtNo1 > 0) statsItems.push(`<strong>${run.weeksAtNo1} 周</strong><span>冠军周数</span>`);
    } else if (activeSingleChart === 'uk' && lm && lm.ukSinglesRun && Array.isArray(lm.ukSinglesRun.points) && lm.ukSinglesRun.points.length >= 2) {
      const run = lm.ukSinglesRun;
      title = '英国官方单曲周榜走势';
      pts = run.points;
      yCap = 100;
      peak = run.peak;
      debutDate = run.debutDate || pts[0].date;
      lastDate = run.lastDate || pts[pts.length - 1].date;
      statsItems = [
        `<strong>#${run.debutRank || pts[0].rank}</strong><span>空降位次</span>`,
        `<strong>${run.weeksInTop10 || 0} 周</strong><span>Top 10</span>`,
        `<strong>${run.totalWeeks || pts.length} 周</strong><span>总在榜</span>`
      ];
      if (run.weeksAtNo1 > 0) statsItems.push(`<strong>${run.weeksAtNo1} 周</strong><span>冠军周数</span>`);
    } else if (activeSingleChart === 'spoDaily' && lm && lm.spotifyDailyRun && Array.isArray(lm.spotifyDailyRun.points) && lm.spotifyDailyRun.points.length >= 2) {
      const run = lm.spotifyDailyRun;
      const off = ta && ta.spotifyDaily && ta.spotifyDaily.peak > 0 ? ta.spotifyDaily : null;
      const isWeeklyArchive = run.granularity === 'weekly';
      streamUnitLabel = isWeeklyArchive ? 'weekly' : 'daily';
      title = isWeeklyArchive ? 'Spotify 全球榜走势（历史按周归档）' : 'Spotify 全球日榜走势';
      pts = run.points;
      yCap = 200;
      peak = off ? Math.min(run.peak, off.peak) : run.peak;
      debutDate = run.debutDate || pts[0].date;
      lastDate = run.lastDate || pts[pts.length - 1].date;
      const totalDays = Math.max(run.totalDays || 0, off ? (off.totalDays || 0) : 0);
      const peakStreams = Math.max(run.peakStreams || 0, off ? (off.peakStreams || 0) : 0);
      const top10Days = Math.max(run.top10Days || 0, off ? (off.top10Days || 0) : 0);
      if (isWeeklyArchive) {
        statsItems = [
          `<strong>#${run.debutRank || pts[0].rank}</strong><span>首周空降</span>`,
          `<strong>${run.totalWeeks || pts.length} 周</strong><span>周榜在榜</span>`,
          `<strong>${totalDays} 天</strong><span>日榜总在榜</span>`
        ];
      } else {
        statsItems = [
          `<strong>#${run.debutRank || pts[0].rank}</strong><span>空降位次</span>`,
          `<strong>${top10Days} 天</strong><span>Top 10</span>`,
          `<strong>${totalDays || pts.length} 天</strong><span>总在榜</span>`
        ];
      }
      if (peakStreams > 0) {
        statsItems.push(`<strong>${escapeHtml(formatStreamsZh(peakStreams))}</strong><span>单日峰值</span>`);
      } else if (run.daysAtPeak > 0) {
        statsItems.push(`<strong>${run.daysAtPeak} 天</strong><span>峰值天数</span>`);
      }
    } else if (activeSingleChart === 'melon' && ta && ta.isKoreanTrack && ta.melonWeeklyRun && Array.isArray(ta.melonWeeklyRun.points) && ta.melonWeeklyRun.points.length >= 2) {
      const run = ta.melonWeeklyRun;
      title = 'Melon 周榜历史走势';
      pts = run.points;
      yCap = 100;
      peak = run.peak;
      debutDate = run.debutDate || pts[0].date;
      lastDate = run.lastDate || pts[pts.length - 1].date;
      statsItems = [
        `<strong>#${run.debutRank || pts[0].rank}</strong><span>空降位次</span>`,
        `<strong>${run.weeksInTop10 || 0} 周</strong><span>Top 10</span>`,
        `<strong>${run.totalWeeks || pts.length} 周</strong><span>总在榜</span>`
      ];
      if (run.weeksAtNo1 > 0) statsItems.push(`<strong>${run.weeksAtNo1} 周</strong><span>冠军周数</span>`);
    } else if (activeSingleChart === 'melon' && ta && ta.isKoreanTrack && ta.melonMonthlyRun && Array.isArray(ta.melonMonthlyRun.points) && ta.melonMonthlyRun.points.length >= 2) {
      const run = ta.melonMonthlyRun;
      title = 'Melon 月榜历史走势';
      pts = run.points;
      yCap = 100;
      peak = run.peak;
      debutDate = run.debutMonth || pts[0].date;
      lastDate = run.lastMonth || pts[pts.length - 1].date;
      statsItems = [
        `<strong>#${run.debutRank || pts[0].rank}</strong><span>首月空降</span>`,
        `<strong>${run.monthsInTop10 || 0} 月</strong><span>Top 10</span>`,
        `<strong>${run.totalMonths || pts.length} 月</strong><span>总在榜</span>`
      ];
      if (run.monthsAtNo1 > 0) statsItems.push(`<strong>${run.monthsAtNo1} 月</strong><span>月冠月数</span>`);
    } else if (activeSingleChart === 'bbJapan' && ta && ta.isJapaneseTrack && ta.bbJapanRun && Array.isArray(ta.bbJapanRun.points) && ta.bbJapanRun.points.length >= 2) {
      const run = ta.bbJapanRun;
      title = 'Billboard Japan Hot 100 周榜走势';
      pts = run.points;
      yCap = 100;
      peak = run.peak;
      debutDate = run.debutDate || pts[0].date;
      lastDate = run.lastDate || pts[pts.length - 1].date;
      statsItems = [
        `<strong>#${run.debutRank || pts[0].rank}</strong><span>空降位次</span>`,
        `<strong>${run.weeksInTop10 || 0} 周</strong><span>Top 10</span>`,
        `<strong>${run.totalWeeks || pts.length} 周</strong><span>总在榜</span>`
      ];
      if (run.weeksAtNo1 > 0) statsItems.push(`<strong>${run.weeksAtNo1} 周</strong><span>冠军周数</span>`);
    }

    if (!title || pts.length < 2) {
      setCollapsibleCard('singleTrajectoryCard', 'bb200-chart-card', null);
      return;
    }

    const W = 312, H = 104, padL = 24, padR = 6, padT = 10, padB = 10;
    const plotW = W - padL - padR;
    const plotH = H - padT - padB;
    const maxRankRaw = Math.max(...pts.map(p => p.rank));
    const yMax = yCap <= 100
      ? (maxRankRaw <= 20 ? 20 : maxRankRaw <= 50 ? 50 : 100)
      : (maxRankRaw <= 20 ? 20 : maxRankRaw <= 50 ? 50 : maxRankRaw <= 100 ? 100 : 200);
    const yMid = Math.round(yMax / 2);

    const xOf = (i) => padL + (i / Math.max(1, pts.length - 1)) * plotW;
    const yOf = (rank) => {
      const clamped = Math.max(1, Math.min(yMax, rank));
      return padT + ((clamped - 1) / Math.max(1, yMax - 1)) * plotH;
    };

    const coords = pts.map((p, i) => ({ x: xOf(i), y: yOf(p.rank), date: p.date, rank: p.rank, streams: p.streams || 0 }));
    const linePath = coords.map((pt, i) => `${i === 0 ? 'M' : 'L'}${pt.x.toFixed(1)},${pt.y.toFixed(1)}`).join(' ');
    const areaPath = `${linePath} L${coords[coords.length - 1].x.toFixed(1)},${(padT + plotH).toFixed(1)} L${coords[0].x.toFixed(1)},${(padT + plotH).toFixed(1)} Z`;

    let peakPt = coords[0];
    for (const pt of coords) {
      if (pt.rank < peakPt.rank) peakPt = pt;
    }

    const fmtReadout = (pt) => {
      let extra = '';
      if (pt.streams > 0) {
        if (streamUnitLabel === 'weekly') extra = ` · 周流媒 ${formatStreamsZh(pt.streams)}`;
        else if (streamUnitLabel === 'daily') extra = ` · ${formatStreamsZh(pt.streams)}`;
      }
      return `#${pt.rank} · ${pt.date}${extra}`;
    };
    const defaultReadout = `峰值 #${peakPt.rank} · ${peakPt.date}`;
    const yLines = [1, yMid, yMax].map((r) => {
      const yy = yOf(r).toFixed(1);
      return `<line class="bb200-grid-line" x1="${padL}" y1="${yy}" x2="${W - padR}" y2="${yy}"/><text class="bb200-axis-lbl" x="${padL - 5}" y="${(Number(yy) + 3.2).toFixed(1)}" text-anchor="end">${r}</text>`;
    }).join('');

    const html = `
      <div class="bb200-head">
        <span class="bb200-title">${escapeHtml(title)}</span>
        <span class="bb200-readout" id="singleChartHoverReadout">${escapeHtml(defaultReadout)}</span>
      </div>
      <div class="bb200-svg-wrap">
        <svg class="bb200-svg" viewBox="0 0 ${W} ${H}" id="singleChartSvg" role="img" aria-label="${escapeHtml(title)}">
          <defs>
            <linearGradient id="singleAreaGrad" x1="0" y1="0" x2="0" y2="1">
              <stop offset="0%" style="stop-color:var(--album-bar);stop-opacity:0.16"/>
              <stop offset="100%" style="stop-color:var(--album-bar);stop-opacity:0"/>
            </linearGradient>
          </defs>
          ${yLines}
          <path d="${areaPath}" fill="url(#singleAreaGrad)"/>
          <path class="bb200-curve" d="${linePath}"/>
          <circle class="bb200-dot-peak" cx="${peakPt.x.toFixed(1)}" cy="${peakPt.y.toFixed(1)}" r="2.8"/>
          <line class="bb200-crosshair hidden" id="singleChartCrosshair" x1="0" y1="${padT}" x2="0" y2="${padT + plotH}"/>
          <circle class="bb200-dot-active hidden" id="singleChartActiveDot" cx="0" cy="0" r="3.4"/>
        </svg>
      </div>
      <div class="bb200-dates">
        <span>${escapeHtml(debutDate)}</span>
        <span>${escapeHtml(lastDate)}</span>
      </div>
      <div class="bb200-stats">
        ${statsItems.map(h => `<div class="bb200-stat-item">${h}</div>`).join('')}
      </div>`;

    setCollapsibleCard('singleTrajectoryCard', 'bb200-chart-card', html, () => {
      const svg = $('singleChartSvg');
      const readout = $('singleChartHoverReadout');
      const crosshair = $('singleChartCrosshair');
      const activeDot = $('singleChartActiveDot');
      if (svg && readout && crosshair && activeDot) {
        const updateAt = (clientX) => {
          const rect = svg.getBoundingClientRect();
          if (rect.width <= 0) return;
          const svgX = ((clientX - rect.left) / rect.width) * W;
          let nearest = coords[0];
          let bestDist = Infinity;
          for (const pt of coords) {
            const d = Math.abs(pt.x - svgX);
            if (d < bestDist) { bestDist = d; nearest = pt; }
          }
          crosshair.setAttribute('x1', nearest.x.toFixed(1));
          crosshair.setAttribute('x2', nearest.x.toFixed(1));
          crosshair.classList.remove('hidden');
          activeDot.setAttribute('cx', nearest.x.toFixed(1));
          activeDot.setAttribute('cy', nearest.y.toFixed(1));
          activeDot.classList.remove('hidden');
          readout.textContent = fmtReadout(nearest);
        };
        const reset = () => {
          crosshair.classList.add('hidden');
          activeDot.classList.add('hidden');
          readout.textContent = defaultReadout;
        };
        svg.addEventListener('mousemove', (e) => updateAt(e.clientX));
        svg.addEventListener('mouseleave', reset);
        svg.addEventListener('touchmove', (e) => {
          if (e.touches && e.touches[0]) updateAt(e.touches[0].clientX);
        }, { passive: true });
        svg.addEventListener('touchend', reset);
      }
    });
  }

  const REGION_ZH_MAP = {
    'United States': '美国',
    'United Kingdom': '英国',
    'Australia': '澳大利亚',
    'Canada': '加拿大',
    'Denmark': '丹麦',
    'New Zealand': '新西兰',
    'Italy': '意大利',
    'Iceland': '冰岛',
    'France': '法国',
    'Germany': '德国',
    'Brazil': '巴西',
    'Japan': '日本',
    'Netherlands': '荷兰',
    'Sweden': '瑞典',
    'Norway': '挪威',
    'Poland': '波兰',
    'Spain': '西班牙',
    'Belgium': '比利时',
    'Switzerland': '瑞士',
    'Austria': '奥地利',
    'Portugal': '葡萄牙',
    'Mexico': '墨西哥',
    'Singapore': '新加坡',
    'Hungary': '匈牙利',
    'Ireland': '爱尔兰',
    'South Korea': '韩国',
    'China': '中国',
    'Argentina': '阿根廷',
    'Chile': '智利',
    'Hong Kong': '中国香港',
    'Finland': '芬兰',
    'Greece': '希腊',
    'Colombia': '哥伦比亚',
    'Czech Republic': '捷克',
    'Slovakia': '斯洛伐克',
    'South Africa': '南非',
    'Russia': '俄罗斯',
    'Taiwan': '中国台湾',
    'India': '印度',
    'Malaysia': '马来西亚',
    'Philippines': '菲律宾',
    'Thailand': '泰国',
    'Indonesia': '印度尼西亚',
    'Turkey': '土耳其',
    'Israel': '以色列',
    'Uruguay': '乌拉圭',
    'Venezuela': '委内瑞拉',
    'Romania': '罗马尼亚'
  };

  function localizeCertRegion(raw) {
    const s = String(raw || '').trim();
    const m = s.match(/^(.+?)\s*(\([^)]+\))$/);
    if (m) {
      const zh = REGION_ZH_MAP[m[1].trim()];
      return zh ? `${zh} ${m[2]}` : s;
    }
    return REGION_ZH_MAP[s] || s;
  }

  function renderCertBreakdown(c) {
    const list = c && Array.isArray(c.certifiedSalesBreakdown) ? c.certifiedSalesBreakdown : [];
    const show = certBreakdownExpanded && list.length > 0 && !(c && c.cmCspcTotal > 0);
    if (!show) {
      setCollapsibleCard('certBreakdownCard', 'cert-breakdown-card', null);
      return;
    }
    const regionsCount = c.certifiedSalesRegions || list.length;
    const rowsHtml = list.map((item) => {
      const unitsNum = Number(item.units || 0);
      const unitsTxt = unitsNum >= 10000 ? formatSalesZh(unitsNum) : unitsNum.toLocaleString('en-US');
      return `<div class="cert-bk-row">
        <span class="cert-bk-region">${escapeHtml(localizeCertRegion(item.region))}</span>
        <span class="cert-bk-award">${escapeHtml(item.award || '实销')}</span>
        <span class="cert-bk-units">${escapeHtml(unitsTxt)}</span>
      </div>`;
    }).join('');
    const usReportedNote = (c.usReportedSales && c.usReportedSales >= 10000)
      ? `（维基美区实销记录：${formatSalesZh(c.usReportedSales)}）`
      : '';
    const html = `
      <div class="cert-bk-head">
        <span class="cert-bk-title">各地官方认证明细</span>
        <span class="cert-bk-count">${regionsCount} 个国家/地区</span>
      </div>
      <div class="cert-bk-rows">${rowsHtml}</div>
      <div class="cert-bk-note">汇总自维基百科公开认证表${escapeHtml(usReportedNote)}；若厂牌长期未更新认证（如部分美区 RIAA），数值会偏低，可点击 CM ↗ 同步精确 CSPC。</div>`;
    setCollapsibleCard('certBreakdownCard', 'cert-breakdown-card', html);
  }

  function renderGrammyCard(c, th) {
    const card = $('grammyCard');
    const panel = $('grammyPanel');
    const cerTag = $('grammyCeremonyTag');
    if (!card || !panel) return;

    const gWins = (c && c.grammyWins) || 0;
    const gNoms = (c && c.grammyNominations) || 0;
    const pass = gWins > 0 || (th.showGrammyNominations !== false && gNoms > 0);
    const shouldShow = Boolean(c && (gWins > 0 || gNoms > 0) && (showHiddenCritics || pass));
    if (!shouldShow) {
      panel.innerHTML = '';
      card.classList.add('hidden');
      if (cerTag) cerTag.classList.add('hidden');
      return;
    }

    const nowDate = new Date();
    const isFutureCeremony = Boolean(
      c && c.grammyYear && (
        c.grammyYear > nowDate.getFullYear()
        || (c.grammyYear === nowDate.getFullYear() && nowDate.getMonth() === 0 && nowDate.getDate() < 25)
      )
    );

    if (cerTag) {
      const cerParts = [];
      if (c.grammyCeremony) cerParts.push(`第 ${c.grammyCeremony} 届`);
      if (c.grammyYear) cerParts.push(`${c.grammyYear}`);
      if (isFutureCeremony && gWins === 0) cerParts.push('待揭晓');
      if (cerParts.length > 0) {
        cerTag.textContent = cerParts.join(' · ');
        cerTag.classList.remove('hidden');
      } else {
        cerTag.textContent = '';
        cerTag.classList.add('hidden');
      }
    }

    const rawEntries = [];
    if (Array.isArray(c.grammyEntries) && c.grammyEntries.length > 0) {
      c.grammyEntries.forEach(e => {
        if (e && e.category) {
          rawEntries.push({ category: e.category, work: e.work || '', won: Boolean(e.won) });
        }
      });
    } else if (Array.isArray(c.grammyHighlights) && c.grammyHighlights.length > 0) {
      c.grammyHighlights.forEach(h => {
        const m = String(h).match(/^(.+?)\s*\((获奖|提名)\)\s*$/);
        if (m) rawEntries.push({ category: m[1].trim(), work: '', won: m[2] === '获奖' });
        else rawEntries.push({ category: String(h).trim(), work: '', won: gWins > 0 });
      });
    }

    // Defensive dedup matching C# MergeGrammyEntries (absorb workless duplicate when same category+won has a work)
    const normCatKey = (s) => String(s || '').trim().toLowerCase().replace(/\s*\/\s*/g, '/').replace(/\s+/g, ' ');
    const normWorkKey = (s) => String(s || '').trim().toLowerCase().replace(/[^a-z0-9\u4e00-\u9fff]+/g, ' ').trim();
    const seenKeys = new Set();
    const pass1 = [];
    rawEntries.forEach(e => {
      const ck = normCatKey(e.category);
      const wk = normWorkKey(e.work);
      const dk = `${ck}|${wk}`;
      if (!seenKeys.has(dk)) {
        seenKeys.add(dk);
        pass1.push({ ...e, _ck: ck, _wk: wk });
      }
    });
    const catsWithWork = new Set();
    pass1.forEach(e => { if (e._wk) catsWithWork.add(`${e._ck}|${e.won}`); });
    const entries = pass1.filter(e => e._wk || !catsWithWork.has(`${e._ck}|${e.won}`));

    const trophySvg = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M6 9H4.5a2.5 2.5 0 0 1 0-5H6"/><path d="M18 9h1.5a2.5 2.5 0 0 0 0-5H18"/><path d="M4 22h16"/><path d="M10 14.66V17c0 .55-.47.98-.97 1.21C7.85 18.75 7 20.24 7 22"/><path d="M14 14.66V17c0 .55.47.98.97 1.21C16.15 18.75 17 20.24 17 22"/><path d="M18 2H6v7a6 6 0 0 0 12 0V2Z"/></svg>`;
    const hasWins = gWins > 0;
    const sumTitle = c.grammyAotyWin ? '年度专辑得主'
      : hasWins ? `获奖 ${gWins} 项`
      : `获得 ${gNoms} 项提名`;
    const sumSub = hasWins
      ? (gNoms > 0 ? `共 ${gNoms} 项官方提名` : '格莱美官方奖项')
      : (c.grammyAotyNom ? '含年度专辑重磅提名' : '格莱美官方提名');
    const kpiVal = hasWins ? gWins : gNoms;
    const kpiUnit = hasWins ? '奖' : '提';

    const COLLAPSED_MAX = 5;
    const canExpand = entries.length > COLLAPSED_MAX;
    const shownEntries = (grammyExpanded || !canExpand) ? entries : entries.slice(0, COLLAPSED_MAX);

    const rowsHtml = shownEntries.map(e => {
      const isAotyWin = e.won && e.category.includes('年度专辑');
      const catText = `${isAotyWin ? '<span class="grammy-star">★</span>' : ''}${escapeHtml(e.category)}`;
      const workHtml = e.work ? `<span class="grammy-work">《${escapeHtml(e.work)}》</span>` : '';
      const badgeCls = e.won ? 'win' : 'nom';
      const badgeTxt = e.won ? '获奖' : (isFutureCeremony ? '待揭晓' : '提名');
      return `<div class="grammy-row ${e.won ? 'is-win' : ''}">
        <div class="grammy-row-main">
          <span class="grammy-cat">${catText}</span>
          ${workHtml}
        </div>
        <span class="grammy-badge ${badgeCls}">${badgeTxt}</span>
      </div>`;
    }).join('');

    const expandHtml = canExpand
      ? `<button class="grammy-expand-btn" data-action="toggle-grammy">${grammyExpanded ? '收起' : `展开全部 ${entries.length} 项`}</button>`
      : '';

    panel.innerHTML = `
      <div class="grammy-summary ${hasWins ? 'has-wins' : ''}">
        <div class="grammy-sum-left">
          <div class="grammy-trophy ${hasWins ? 'win' : ''}">${trophySvg}</div>
          <div class="grammy-sum-text">
            <span class="grammy-sum-title">${escapeHtml(sumTitle)}</span>
            <span class="grammy-sum-sub">${escapeHtml(sumSub)}</span>
          </div>
        </div>
        <div class="grammy-kpi ${hasWins ? 'win' : ''}">${kpiVal}<span class="grammy-kpi-unit">${kpiUnit}</span></div>
      </div>
      ${entries.length > 0 ? `<div class="grammy-rows">${rowsHtml}</div>` : ''}
      ${expandHtml}`;
    card.classList.remove('hidden');
  }

  function renderGmaCard(c, th) {
    const card = $('gmaCard');
    const panel = $('gmaPanel');
    const cerTag = $('gmaCeremonyTag');
    if (!card || !panel) return;

    const gWins = (c && c.gmaWins) || 0;
    const gNoms = (c && c.gmaNominations) || 0;
    const pass = gWins > 0 || (th.showGmaNominations !== false && gNoms > 0);
    const shouldShow = Boolean(c && (gWins > 0 || gNoms > 0) && (showHiddenCritics || pass));
    if (!shouldShow) {
      panel.innerHTML = '';
      card.classList.add('hidden');
      if (cerTag) cerTag.classList.add('hidden');
      return;
    }

    if (cerTag) {
      const cerParts = [];
      if (c.gmaCeremony) cerParts.push(`第 ${c.gmaCeremony} 届`);
      if (c.gmaYear) cerParts.push(`${c.gmaYear}`);
      if (cerParts.length > 0) {
        cerTag.textContent = cerParts.join(' · ');
        cerTag.classList.remove('hidden');
      } else {
        cerTag.textContent = '';
        cerTag.classList.add('hidden');
      }
    }

    const entries = Array.isArray(c.gmaEntries)
      ? c.gmaEntries.filter(e => e && e.category).map(e => ({
          category: e.category,
          work: e.work || '',
          recipient: e.recipient || '',
          won: Boolean(e.won)
        }))
      : [];

    const trophySvg = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M6 9H4.5a2.5 2.5 0 0 1 0-5H6"/><path d="M18 9h1.5a2.5 2.5 0 0 0 0-5H18"/><path d="M4 22h16"/><path d="M10 14.66V17c0 .55-.47.98-.97 1.21C7.85 18.75 7 20.24 7 22"/><path d="M14 14.66V17c0 .55.47.98.97 1.21C16.15 18.75 17 20.24 17 22"/><path d="M18 2H6v7a6 6 0 0 0 12 0V2Z"/></svg>`;
    const hasWins = gWins > 0;
    const sumTitle = c.gmaAlbumOfYearWin ? '年度专辑得主'
      : c.gmaMandarinAlbumWin ? '最佳华语专辑得主'
      : hasWins ? `获奖 ${gWins} 项`
      : `获得 ${gNoms} 项入围`;
    const sumSub = hasWins
      ? (gNoms > 0 ? `共 ${gNoms} 项官方入围` : '台湾金曲奖官方奖项')
      : (c.gmaBestAlbumNom ? '含年度/最佳专辑重磅入围' : '台湾金曲奖官方入围');
    const kpiVal = hasWins ? gWins : gNoms;
    const kpiUnit = hasWins ? '奖' : '提';

    const COLLAPSED_MAX = 5;
    const canExpand = entries.length > COLLAPSED_MAX;
    const shownEntries = (gmaExpanded || !canExpand) ? entries : entries.slice(0, COLLAPSED_MAX);

    const isMajorAlbumCat = (cat) => /(?:年度专辑|最佳华语专辑|最佳国语专辑|最佳流行音乐演唱专辑|最佳演唱专辑|最佳台语专辑|最佳客语专辑|最佳原住民语专辑)/.test(cat);

    const rowsHtml = shownEntries.map(e => {
      const showStar = e.won && isMajorAlbumCat(e.category);
      const catText = `${showStar ? '<span class="grammy-star">★</span>' : ''}${escapeHtml(e.category)}`;
      const subParts = [];
      if (e.work) subParts.push(`《${e.work}》`);
      if (e.recipient) subParts.push(e.recipient);
      const workHtml = subParts.length > 0 ? `<span class="grammy-work">${escapeHtml(subParts.join(' · '))}</span>` : '';
      const badgeCls = e.won ? 'win' : 'nom';
      const badgeTxt = e.won ? '获奖' : '入围';
      return `<div class="grammy-row ${e.won ? 'is-win' : ''}">
        <div class="grammy-row-main">
          <span class="grammy-cat">${catText}</span>
          ${workHtml}
        </div>
        <span class="grammy-badge ${badgeCls}">${badgeTxt}</span>
      </div>`;
    }).join('');

    const expandHtml = canExpand
      ? `<button class="grammy-expand-btn" data-action="toggle-gma">${gmaExpanded ? '收起' : `展开全部 ${entries.length} 项`}</button>`
      : '';

    panel.innerHTML = `
      <div class="grammy-summary ${hasWins ? 'has-wins' : ''}">
        <div class="grammy-sum-left">
          <div class="grammy-trophy ${hasWins ? 'win' : ''}">${trophySvg}</div>
          <div class="grammy-sum-text">
            <span class="grammy-sum-title">${escapeHtml(sumTitle)}</span>
            <span class="grammy-sum-sub">${escapeHtml(sumSub)}</span>
          </div>
        </div>
        <div class="grammy-kpi ${hasWins ? 'win' : ''}">${kpiVal}<span class="grammy-kpi-unit">${kpiUnit}</span></div>
      </div>
      ${entries.length > 0 ? `<div class="grammy-rows">${rowsHtml}</div>` : ''}
      ${expandHtml}`;
    card.classList.remove('hidden');
  }

  const AWARD_META = {
    KMA:  { name: '韩国大众音乐赏', short: 'KMA',   order: 1 },
    GDA:  { name: '金唱片奖',       short: '金唱片', order: 2 },
    MMA:  { name: 'MMA',            short: 'MMA',   order: 3 },
    MAMA: { name: 'MAMA 大赏',      short: 'MAMA',  order: 4 },
    CDSA: { name: '日本 CD 店大赏', short: 'CD店',  order: 1 },
    JRA:  { name: '日本唱片大赏',   short: '唱片赏', order: 2 },
    MAJ:  { name: 'MAJ 日本音乐奖', short: 'MAJ',   order: 3 }
  };

  function getAwardShortLabel(code) {
    return (AWARD_META[code] && AWARD_META[code].short) || code || '';
  }

  function getAwardFullName(code) {
    return (AWARD_META[code] && AWARD_META[code].name) || code || '';
  }

  function buildRegionalEntrySub(e) {
    const parts = [getAwardFullName(e.award)];
    if (e.ceremony > 0) parts.push(`第 ${e.ceremony} 届`);
    if (e.year > 0) parts.push(`${e.year}`);
    return parts.filter(Boolean).join(' · ');
  }

  function getRegionalBadgeText(e) {
    if (e.won) return '获奖';
    if (e.award === 'CDSA' && /入赏/.test(e.category || '')) return '入赏';
    if (e.award === 'JRA' && /优秀作品/.test(e.category || '')) return '入围';
    return '入围';
  }

  function renderRegionalAwardCard(cfg) {
    const card = $(cfg.cardId);
    const panel = $(cfg.panelId);
    const tagEl = $(cfg.tagId);
    if (!card || !panel) return false;

    const rawEntries = Array.isArray(cfg.entries) ? cfg.entries.filter(e => e && e.category) : [];
    const wins = cfg.wins || rawEntries.filter(e => e.won).length;
    const noms = cfg.noms || rawEntries.length;
    const allowNoms = cfg.showNoms !== false;
    const visibleEntries = allowNoms ? rawEntries : rawEntries.filter(e => e.won);
    const pass = wins > 0 || (allowNoms && noms > 0);
    const shouldShow = Boolean((wins > 0 || noms > 0) && (showHiddenCritics || pass));
    if (!shouldShow) {
      panel.innerHTML = '';
      card.classList.add('hidden');
      if (tagEl) { tagEl.textContent = ''; tagEl.classList.add('hidden'); }
      return false;
    }

    if (tagEl) {
      const distinctCodes = [];
      for (const e of rawEntries) {
        if (e.award && !distinctCodes.includes(e.award)) distinctCodes.push(e.award);
      }
      distinctCodes.sort((a, b) => ((AWARD_META[a] && AWARD_META[a].order) || 9) - ((AWARD_META[b] && AWARD_META[b].order) || 9));
      const tagText = distinctCodes.map(getAwardShortLabel).filter(Boolean).join(' · ');
      if (tagText) {
        tagEl.textContent = tagText;
        tagEl.classList.remove('hidden');
      } else {
        tagEl.textContent = '';
        tagEl.classList.add('hidden');
      }
    }

    const entries = showHiddenCritics ? rawEntries : visibleEntries;
    const hasWins = wins > 0;
    const majorWinEntry = rawEntries.find(e => e.won && e.major);
    let sumTitle;
    if (majorWinEntry) {
      if (cfg.region === 'kr') {
        sumTitle = majorWinEntry.category === '唱片大赏' ? '金唱片大赏得主' : '年度专辑大赏得主';
      } else {
        sumTitle = majorWinEntry.award === 'CDSA' ? 'CD 店大赏得主'
          : majorWinEntry.award === 'JRA' ? '唱片大赏最佳专辑'
          : 'MAJ 年度专辑得主';
      }
    } else if (hasWins) {
      sumTitle = `获奖 ${wins} 项`;
    } else {
      sumTitle = `获得 ${noms} 项${cfg.region === 'jp' && rawEntries.every(e => e.award === 'CDSA') ? '入赏' : '入围'}`;
    }

    const sumSub = hasWins
      ? (noms > wins ? `共 ${noms} 项官方荣誉与入围` : cfg.defaultSub)
      : cfg.defaultNomSub;
    const kpiVal = hasWins ? wins : noms;
    const kpiUnit = hasWins ? '奖' : '提';
    const trophySvg = `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M6 9H4.5a2.5 2.5 0 0 1 0-5H6"/><path d="M18 9h1.5a2.5 2.5 0 0 0 0-5H18"/><path d="M4 22h16"/><path d="M10 14.66V17c0 .55-.47.98-.97 1.21C7.85 18.75 7 20.24 7 22"/><path d="M14 14.66V17c0 .55.47.98.97 1.21C16.15 18.75 17 20.24 17 22"/><path d="M18 2H6v7a6 6 0 0 0 12 0V2Z"/></svg>`;

    const COLLAPSED_MAX = 5;
    const canExpand = entries.length > COLLAPSED_MAX;
    const shownEntries = (cfg.expanded || !canExpand) ? entries : entries.slice(0, COLLAPSED_MAX);

    const rowsHtml = shownEntries.map(e => {
      const showStar = Boolean(e.won && e.major);
      const catText = `${showStar ? '<span class="grammy-star">★</span>' : ''}${escapeHtml(e.category)}`;
      const subText = buildRegionalEntrySub(e);
      const workHtml = subText ? `<span class="grammy-work">${escapeHtml(subText)}</span>` : '';
      const badgeCls = e.won ? 'win' : 'nom';
      const badgeTxt = getRegionalBadgeText(e);
      return `<div class="grammy-row ${e.won ? 'is-win' : ''}">
        <div class="grammy-row-main">
          <span class="grammy-cat">${catText}</span>
          ${workHtml}
        </div>
        <span class="grammy-badge ${badgeCls}">${badgeTxt}</span>
      </div>`;
    }).join('');

    const expandHtml = canExpand
      ? `<button class="grammy-expand-btn" data-action="${cfg.action}">${cfg.expanded ? '收起' : `展开全部 ${entries.length} 项`}</button>`
      : '';

    panel.innerHTML = `
      <div class="grammy-summary ${hasWins ? 'has-wins' : ''}">
        <div class="grammy-sum-left">
          <div class="grammy-trophy ${hasWins ? 'win' : ''}">${trophySvg}</div>
          <div class="grammy-sum-text">
            <span class="grammy-sum-title">${escapeHtml(sumTitle)}</span>
            <span class="grammy-sum-sub">${escapeHtml(sumSub)}</span>
          </div>
        </div>
        <div class="grammy-kpi ${hasWins ? 'win' : ''}">${kpiVal}<span class="grammy-kpi-unit">${kpiUnit}</span></div>
      </div>
      ${entries.length > 0 ? `<div class="grammy-rows">${rowsHtml}</div>` : ''}
      ${expandHtml}`;
    card.classList.remove('hidden');
    return true;
  }

  function renderSingleAwardsPanel(ta, th, hasTiles) {
    const panel = $('singleAwardsPanel');
    if (!panel) return false;
    const raw = [];
    if (ta && Array.isArray(ta.krSingleAwards)) raw.push(...ta.krSingleAwards);
    if (ta && Array.isArray(ta.jpSingleAwards)) raw.push(...ta.jpSingleAwards);
    const allowNoms = th.showEastAsianAwardNominations !== false;
    const filtered = (showHiddenCritics || allowNoms) ? raw : raw.filter(e => e && e.won);
    if (filtered.length === 0) {
      panel.innerHTML = '';
      panel.classList.add('hidden');
      panel.classList.remove('is-standalone');
      return false;
    }

    const sorted = [...filtered].sort((a, b) =>
      (b.won ? 1 : 0) - (a.won ? 1 : 0)
      || (b.major ? 1 : 0) - (a.major ? 1 : 0)
      || (b.year || 0) - (a.year || 0)
    );
    const shown = sorted.slice(0, 8);
    const rowsHtml = shown.map(e => {
      const showStar = Boolean(e.won && e.major);
      const catText = `${showStar ? '<span class="grammy-star">★</span>' : ''}${escapeHtml(e.category)}`;
      const subText = buildRegionalEntrySub(e);
      const workHtml = subText ? `<span class="grammy-work">${escapeHtml(subText)}</span>` : '';
      const badgeCls = e.won ? 'win' : 'nom';
      const badgeTxt = getRegionalBadgeText(e);
      return `<div class="grammy-row ${e.won ? 'is-win' : ''}">
        <div class="grammy-row-main">
          <span class="grammy-cat">${catText}</span>
          ${workHtml}
        </div>
        <span class="grammy-badge ${badgeCls}">${badgeTxt}</span>
      </div>`;
    }).join('');

    panel.innerHTML = `<div class="grammy-rows">${rowsHtml}</div>`;
    panel.classList.toggle('is-standalone', !hasTiles);
    panel.classList.remove('hidden');
    return true;
  }

  function renderCritics(c, isLoading, th, lm, ta, settings, np) {
    const effSettings = settings || appState.settings || {};
    const effNp = np || (demoMode ? DEMO_ALBUMS[demoIndex].nowPlaying : appState.nowPlaying) || {};
    const sig = JSON.stringify({
      c, lm, ta, isLoading, th,
      secOrder: effSettings.sectionOrder,
      popPrio: effSettings.prioritizeCommercialForMainstreamPop !== false,
      npGenre: effNp.genre || '',
      showHiddenCritics, yearEndExpanded, decadeListsExpanded, bb200ChartExpanded,
      activeYearEndChart, activeSingleChart, activeSingleYearEndChart,
      certBreakdownExpanded, grammyExpanded, gmaExpanded, krAwardsExpanded, jpAwardsExpanded
    });
    if (sig === lastCriticsSig) return;
    lastCriticsSig = sig;

    $('criticsLoading').classList.toggle('hidden', !isLoading);

    const wikiBtn = $('btnWikiLink');
    const mbBtn = $('btnMbLink');
    const rymBtn = $('btnRymLink');
    const aotyBtn = $('btnAotyLink');
    const cmBtn = $('btnCmLink');
    const riaaBtn = $('btnRiaaLink');
    const kworbBtn = $('btnKworbLink');
    const spoDailyBtn = $('btnSpoDailyLink');
    const ukBtn = $('btnUkChartLink');
    const hddBtn = $('btnHddLink');
    const melonBtn = $('btnMelonLink');
    const hasWiki = Boolean(c && c.wikipediaUrl);
    const hasMb = Boolean(c && c.musicBrainzUrl);
    const hasRym = Boolean(c && c.rymUrl);
    const hasAoty = Boolean(c && c.aotyUrl);
    const hasCm = Boolean(c && c.cmUrl);
    const hasRiaa = Boolean(c && c.riaaUrl);
    const hasKworb = Boolean(lm && lm.spotify && lm.spotify.kworbAlbumsUrl);
    const spoDailyUrl = (lm && lm.spotifyDailyRun && lm.spotifyDailyRun.kworbTrackUrl)
      || (ta && ta.spotifyDaily && ta.spotifyDaily.kworbTrackUrl)
      || '';
    const hasSpoDaily = Boolean(spoDailyUrl);
    const ukUrl = (lm && lm.ukSinglesRun && lm.ukSinglesRun.sourceUrl) || '';
    const hasUk = Boolean(ukUrl);
    const hasHdd = Boolean(lm && (lm.hddWeekly || lm.hddYtd));
    const melonUrl = (lm && lm.melonRealtime && lm.melonRealtime.songUrl)
      || (lm && lm.melonDaily && lm.melonDaily.songUrl)
      || (ta && ta.melonWeeklyRun && ta.melonWeeklyRun.songId
        ? `https://www.melon.com/song/detail.htm?songId=${ta.melonWeeklyRun.songId}`
        : (ta && ta.melonMonthlyRun && ta.melonMonthlyRun.songId
          ? `https://www.melon.com/song/detail.htm?songId=${ta.melonMonthlyRun.songId}`
          : ''));
    const hasMelon = Boolean(melonUrl);
    wikiBtn.classList.toggle('hidden', !hasWiki);
    if (mbBtn) {
      mbBtn.classList.toggle('hidden', !hasMb);
      mbBtn.dataset.url = (c && c.musicBrainzUrl) || '';
    }
    rymBtn.classList.toggle('hidden', !hasRym);
    aotyBtn.classList.toggle('hidden', !hasAoty);
    if (cmBtn) {
      cmBtn.classList.toggle('hidden', !hasCm);
      cmBtn.dataset.url = (c && c.cmUrl) || '';
    }
    if (riaaBtn) {
      riaaBtn.classList.toggle('hidden', !hasRiaa);
      riaaBtn.dataset.url = (c && c.riaaUrl) || '';
    }
    if (kworbBtn) {
      kworbBtn.classList.toggle('hidden', !hasKworb);
      kworbBtn.dataset.url = (lm && lm.spotify && lm.spotify.kworbAlbumsUrl) || '';
    }
    if (spoDailyBtn) {
      spoDailyBtn.classList.toggle('hidden', !hasSpoDaily);
      spoDailyBtn.dataset.url = spoDailyUrl;
    }
    if (ukBtn) {
      ukBtn.classList.toggle('hidden', !hasUk);
      ukBtn.dataset.url = ukUrl;
    }
    if (hddBtn) {
      hddBtn.classList.toggle('hidden', !hasHdd);
      hddBtn.dataset.url = 'https://www.hitsdailydouble.com/charts/hits-top-50';
    }
    if (melonBtn) {
      melonBtn.classList.toggle('hidden', !hasMelon);
      melonBtn.dataset.url = melonUrl;
    }
    wikiBtn.dataset.url = (c && c.wikipediaUrl) || '';
    rymBtn.dataset.url = (c && c.rymUrl) || '';
    aotyBtn.dataset.url = (c && c.aotyUrl) || '';
    const sourcesRow = $('sourcesRow');
    if (sourcesRow) {
      sourcesRow.classList.toggle('hidden', !(hasWiki || hasMb || hasRym || hasAoty || hasCm || hasRiaa || hasKworb || hasSpoDaily || hasUk || hasHdd || hasMelon));
    }

    const honors = [];
    const criticTiles = [];
    const commercialTiles = [];
    const singleTiles = [];

    const tile = (pass, name, val, unit, sub, subCls = '', title = '', extra = {}) => ({
      pass,
      name,
      val,
      unit,
      sub,
      subCls,
      title,
      action: extra.action || '',
      isOpen: Boolean(extra.isOpen)
    });

    const renderTileHtml = (t, isSpan2) => {
      const valHtml = `${t.val}${t.unit ? `<span class="score-unit">${t.unit}</span>` : ''}`;
      const titleAttr = t.title ? ` title="${escapeHtml(t.title)}"` : '';
      const actionAttr = t.action ? ` data-action="${t.action}"` : '';
      const chevronHtml = t.action ? `<span class="tile-chevron">›</span>` : '';
      const clsList = ['score-tile'];
      if (isSpan2) clsList.push('span-2');
      if (!t.pass) clsList.push('dimmed');
      if (t.action) clsList.push('clickable');
      if (t.isOpen) clsList.push('is-open');

      if (isSpan2) {
        return `<div class="${clsList.join(' ')}"${titleAttr}${actionAttr}>
          <div class="score-tile-main">
            <span class="score-tile-name">${t.name}${chevronHtml}</span>
            <span class="score-tile-sub ${t.subCls}">${t.sub}</span>
          </div>
          <span class="score-tile-val">${valHtml}</span>
        </div>`;
      }
      return `<div class="${clsList.join(' ')}"${titleAttr}${actionAttr}>
        <span class="score-tile-name">${t.name}${chevronHtml}</span>
        <span class="score-tile-val">${valHtml}</span>
        <span class="score-tile-sub ${t.subCls}">${t.sub}</span>
      </div>`;
    };

    const rs500El = $('rs500Banner');
    const hasRs500 = Boolean(c && c.rs500Rank && c.rs500Rank <= 500);
    if (rs500El) {
      if (hasRs500) {
        const tier = c.rs500Rank <= 10 ? '殿堂级神作 · Top 10'
          : c.rs500Rank <= 50 ? '传世经典 · Top 50'
          : c.rs500Rank <= 100 ? '必听经典 · Top 100'
          : `权威入选 · ${c.rs500Edition || '2023'} 版`;
        rs500El.innerHTML = `
          <div class="rs500-left">
            <span class="rs500-eyebrow"><svg viewBox="0 0 24 24" fill="currentColor"><path d="M12 2.2l2.92 6.08 6.68.92-4.86 4.68 1.18 6.64L12 17.34l-5.92 3.18 1.18-6.64-4.86-4.68 6.68-.92z"/></svg>ROLLING STONE 500</span>
            <span class="rs500-title">滚石 500 大专辑</span>
            <span class="rs500-sub">${escapeHtml(tier)}</span>
          </div>
          <div class="rs500-rank"><span class="rs500-hash">#</span>${c.rs500Rank}</div>`;
        rs500El.classList.remove('hidden');
      } else {
        rs500El.innerHTML = '';
        rs500El.classList.add('hidden');
      }
    }

    if (c) {
      // Quiet Apple Music Lossless-style metadata tags (RS 500 has its own editorial banner; cap to 4)
      if (c.grammyAotyWin) {
        honors.push({ cls: 'accent', text: '格莱美年度专辑' });
      } else if (c.grammyWins && c.grammyWins > 0) {
        honors.push({ cls: '', text: `格莱美 ${c.grammyWins} 奖` });
      }
      if (c.gmaAlbumOfYearWin) {
        honors.push({ cls: 'accent', text: '金曲奖年度专辑' });
      } else if (c.gmaMandarinAlbumWin) {
        honors.push({ cls: 'accent', text: '金曲最佳华语专辑' });
      } else if (c.gmaWins && c.gmaWins > 0) {
        honors.push({ cls: '', text: `金曲奖 ${c.gmaWins} 奖` });
      }
      if (c.krAwardMajorWin) {
        honors.push({ cls: 'accent', text: '韩乐大赏专辑' });
      } else if (c.krAwardWins && c.krAwardWins > 0) {
        honors.push({ cls: '', text: `韩乐 ${c.krAwardWins} 奖` });
      }
      if (c.jpAwardMajorWin) {
        honors.push({ cls: 'accent', text: '日乐大赏专辑' });
      } else if (c.jpAwardWins && c.jpAwardWins > 0) {
        honors.push({ cls: '', text: `日乐 ${c.jpAwardWins} 奖` });
      }
      if (c.mtc2000sRank && (showHiddenCritics || c.mtc2000sRank <= th.maxAoty2010sRank)) {
        honors.push({ cls: 'tint', text: `MTC 00s · #${c.mtc2000sRank}` });
      }
      if (c.aoty2010sRank && (showHiddenCritics || c.aoty2010sRank <= th.maxAoty2010sRank)) {
        honors.push({ cls: 'tint', text: `AOTY 10s · #${c.aoty2010sRank}` });
      }
      if (c.billboard200Peak === 1) {
        honors.push({ cls: 'tint', text: 'BB200 · #1' });
      }
      if (Array.isArray(c.ifpiAlbumRanks) && c.ifpiAlbumRanks.some(x => x.rank === 1 && x.chart === 'global_album')) {
        honors.push({ cls: 'accent', text: 'IFPI 全球年冠' });
      }
      if (c.pitchforkBnm) {
        honors.push({ cls: 'tint', text: 'Pitchfork BNM' });
      } else if (c.pitchforkBnr) {
        honors.push({ cls: '', text: 'Pitchfork BNR' });
      }
      if (c.metacriticMustHear && c.metacriticScore >= th.minMetacritic) {
        honors.push({ cls: 'tint', text: 'Must-Hear' });
      }
      if (honors.length > 4) {
        honors.length = 4;
      }

      // 0. Priority Decade Lists right underneath Rolling Stone 500
      if (c.mtc2000sRank != null) {
        const pass = c.mtc2000sRank <= th.maxAoty2010sRank;
        criticTiles.push(tile(pass, 'MTC 00s 十年榜', `#${c.mtc2000sRank}`, '', '2000s 十年最佳'));
      }
      if (c.aoty2010sRank != null) {
        const pass = c.aoty2010sRank <= th.maxAoty2010sRank;
        const sub = c.aoty2010sListsCount
          ? `${c.aoty2010sListsCount} 榜入选${c.aoty2010sPoints ? ` · ${c.aoty2010sPoints} 分` : ''}`
          : '2010s 十年最佳';
        criticTiles.push(tile(pass, 'AOTY 10s 十年榜', `#${c.aoty2010sRank}`, '', sub));
      }

      // 1. Metacritic
      if (c.metacriticScore != null) {
        const pass = c.metacriticScore >= th.minMetacritic;
        const dotCls = c.metacriticScore >= 61 ? 'green' : c.metacriticScore >= 40 ? 'yellow' : 'red';
        const sub = `${c.metacriticMustHear ? 'Must-Hear · ' : ''}${c.metacriticReviewCount ? `${c.metacriticReviewCount} 家乐评` : '媒体综合'}`;
        criticTiles.push(tile(pass, `Metacritic<i class="mtc-dot ${dotCls}"></i>`, c.metacriticScore, '', sub));
      }

      // 2. Pitchfork
      if (c.pitchforkScore != null) {
        const pass = c.pitchforkScore >= th.minPitchfork || c.pitchforkBnm || c.pitchforkBnr;
        const isAccentSub = c.pitchforkBnm || c.pitchforkBnr;
        const sub = c.pitchforkBnm ? 'Best New Music' : c.pitchforkBnr ? 'Best New Reissue' : '10 分制';
        criticTiles.push(tile(pass, 'Pitchfork', c.pitchforkScore.toFixed(1), '', sub, isAccentSub ? 'sub-accent' : ''));
      }

      // 3. Rolling Stone
      if (c.rollingStoneScore != null) {
        const pass = c.rollingStoneScore >= th.minRollingStone;
        criticTiles.push(tile(pass, 'Rolling Stone', c.rollingStoneScore.toFixed(1), '/ 5', formatStarsSvg(c.rollingStoneScore), 'stars-sub'));
      }

      // 4. Slant Magazine
      if (c.slantScore != null) {
        const pass = c.slantScore >= th.minSlant;
        criticTiles.push(tile(pass, 'Slant', c.slantScore.toFixed(1), '/ 5', formatStarsSvg(c.slantScore), 'stars-sub'));
      }

      // 5. RYM User Score (hidden by default unless explicitly enabled in settings)
      const showRym = th.showRymScore === true;
      if (showRym && c.rymScore != null) {
        const pass = c.rymScore >= th.minRym;
        const cntTxt = c.rymRatingCount
          ? (c.rymRatingCount >= 1000 ? `${(c.rymRatingCount / 1000).toFixed(1)}k 评` : `${c.rymRatingCount} 评`)
          : '';
        let sub = 'Rate Your Music';
        if (c.rymRank && c.rymRank <= 500 && cntTxt) sub = `总榜 #${c.rymRank} · ${cntTxt}`;
        else if (c.rymRank && c.rymRank <= 500) sub = `总榜 #${c.rymRank}`;
        else if (cntTxt) sub = cntTxt;
        criticTiles.push(tile(pass, 'RYM', c.rymScore.toFixed(2), '/ 5', sub));
      }

      // 6. AOTY User Score
      if (c.aotyUserScore != null) {
        const pass = c.aotyUserScore >= th.minAotyUser;
        const cnt = c.aotyUserRatingCount
          ? (c.aotyUserRatingCount >= 1000 ? `${(c.aotyUserRatingCount / 1000).toFixed(1)}k 评` : `${c.aotyUserRatingCount} 评`)
          : '用户口碑';
        criticTiles.push(tile(pass, 'AOTY 用户', c.aotyUserScore, '', cnt));
      }

      // 6.5 MusicBrainz Official Community Rating (silent fallback only when visible RYM & AOTY are absent)
      if (!(showRym && c.rymScore != null) && c.aotyUserScore == null && c.musicBrainzScore != null) {
        const minMb = th.minMusicBrainz != null ? th.minMusicBrainz : DEFAULT_THRESHOLDS.minMusicBrainz;
        const pass = c.musicBrainzScore >= minMb;
        const mbSub = c.musicBrainzVotes ? `${c.musicBrainzVotes} 人评分` : '社区评分';
        criticTiles.push(tile(pass, 'MusicBrainz', c.musicBrainzScore.toFixed(2), '/ 5', mbSub));
      }

      // 7. Commercial & Sales Section (separated from Critics)
      if (c.billboard200Peak != null) {
        const pass = c.billboard200Peak <= th.maxBillboard200Peak;
        const run = c.bb200Run;
        const hasChart = Boolean(run && Array.isArray(run.points) && run.points.length >= 2);
        const no1 = (run && run.weeksAtNo1) || c.billboard200WeeksAtNo1 || 0;
        let sub = '最高位次';
        if (run && run.totalWeeks) {
          sub = no1 > 0 ? `夺冠 ${no1} 周 · 在榜 ${run.totalWeeks} 周` : `在榜 ${run.totalWeeks} 周 · 走势`;
        }
        commercialTiles.push(tile(
          pass,
          'Billboard 200',
          `#${c.billboard200Peak}`,
          '',
          sub,
          '',
          hasChart ? '点击展开/收起 Billboard 200 历史走势图' : '',
          hasChart ? { action: 'toggle-bb200', isOpen: bb200ChartExpanded } : {}
        ));
      }

      if (c.bb200PeakWeekUnits != null && c.bb200PeakWeekUnits > 0) {
        const pass = c.billboard200Peak == null || c.billboard200Peak <= th.maxBillboard200Peak || c.bb200PeakWeekUnits >= 50000;
        const wp = formatWeeklyUnitsZhParts(c.bb200PeakWeekUnits);
        commercialTiles.push(tile(
          pass,
          'BB200 最高单周',
          wp.val,
          wp.unit,
          escapeHtml(c.bb200PeakWeekNote || '单周最高销量'),
          '',
          'US Billboard 200 单周最高销量 / 等效销量 (EAS)'
        ));
      }

      if (c.oriconPeak != null && c.oriconPeak > 0 && (c.oriconPeak === 1 || c.isJapaneseAlbum || (c.billboard200Peak == null && c.oriconPeak <= 10))) {
        const pass = c.oriconPeak <= th.maxBillboard200Peak;
        let sub = '日本公信榜周榜峰值';
        if (c.oriconPeak === 1) {
          const oParts = [];
          if (c.oriconWeeksAtNo1 > 0) oParts.push(`夺冠 ${c.oriconWeeksAtNo1} 周`);
          if (c.oriconPeakWeeklySales > 0) {
            const owp = formatWeeklyUnitsZhParts(c.oriconPeakWeeklySales);
            oParts.push(`周销 ${owp.val}${owp.unit}`);
          }
          sub = oParts.length > 0 ? oParts.join(' · ') : '日本公信榜周冠';
        }
        commercialTiles.push(tile(
          pass,
          'Oricon 专辑榜',
          `#${c.oriconPeak}`,
          '',
          sub,
          c.oriconPeak === 1 ? 'sub-accent' : '',
          c.oriconPeak === 1 ? '日本 Oricon 专辑周榜冠军（历史周冠库）' : '日本 Oricon 专辑周榜历史峰值（维基百科）'
        ));
      }

      if (Array.isArray(c.bb200YearEndRanks) && c.bb200YearEndRanks.length > 0) {
        const sortedBbYe = [...c.bb200YearEndRanks].sort((a, b) => a.rank - b.rank || a.year - b.year);
        const best = sortedBbYe[0];
        const byYear = [...c.bb200YearEndRanks].sort((a, b) => a.year - b.year);
        const hasMultiYear = byYear.length >= 2;
        const sub = byYear.length === 1
          ? `${best.year} 年终榜`
          : byYear.length <= 2
            ? byYear.map(x => `${x.year} #${x.rank}`).join(' · ')
            : `${best.year} 年最佳 · 上榜 ${byYear.length} 年`;
        const tip = `${hasMultiYear ? '点击展开/收起折线图 · ' : ''}Billboard 200 历年年终专辑榜：${byYear.map(x => `${x.year} #${x.rank}`).join(' / ')}`;
        commercialTiles.push(tile(
          true,
          'BB200 年终',
          `#${best.rank}`,
          '',
          sub,
          best.rank === 1 ? 'sub-accent' : '',
          tip,
          hasMultiYear ? { action: 'toggle-yechart:bb200ye', isOpen: activeYearEndChart === 'bb200ye' } : {}
        ));
      }

      if (Array.isArray(c.ifpiAlbumRanks) && c.ifpiAlbumRanks.length > 0) {
        const allFmt = c.ifpiAlbumRanks.filter(x => x.chart !== 'album_sales');
        const pool = allFmt.length > 0 ? allFmt : c.ifpiAlbumRanks;
        const sortedIfpi = [...pool].sort((a, b) => a.rank - b.rank || a.year - b.year);
        const best = sortedIfpi[0];
        const distinctYears = new Set(pool.map(x => x.year)).size;
        const hasMultiYear = distinctYears >= 2;
        const isSalesOnly = allFmt.length === 0;
        const subParts = [];
        if (pool.length === 1) {
          subParts.push(isSalesOnly ? `${best.year} 全球实销` : `${best.year} 全球年榜`);
          if (best.units) subParts.push(best.units);
        } else {
          subParts.push(pool.slice(0, 2).map(x => `${x.year} #${x.rank}`).join(' · '));
        }
        const tip = `${hasMultiYear ? '点击展开/收起折线图 · ' : ''}IFPI 官方全球专辑年榜：${c.ifpiAlbumRanks.map(x => `${x.year} ${x.chart === 'album_sales' ? '实销' : '全格式'} #${x.rank}${x.units ? ` (${x.units})` : ''}`).join(' / ')}`;
        commercialTiles.push(tile(
          true,
          'IFPI 全球专辑',
          `#${best.rank}`,
          '',
          escapeHtml(subParts.join(' · ')),
          best.rank === 1 ? 'sub-accent' : '',
          tip,
          hasMultiYear ? { action: 'toggle-yechart:ifpiAlbum', isOpen: activeYearEndChart === 'ifpiAlbum' } : {}
        ));
      }

      if (c.riaaUnits != null && c.riaaUnits > 0 && c.riaaAward) {
        const yrMatch = String(c.riaaCertDate || '').match(/(19|20)\d{2}/);
        const riaaSubParts = [`美区 ${formatSalesZh(c.riaaUnits)}`];
        if (yrMatch) riaaSubParts.push(yrMatch[0]);
        const tip = `美国唱片业协会 (RIAA) 官方专辑认证：${c.riaaAward}（${formatSalesZh(c.riaaUnits)}）${c.riaaCertDate ? ` · 认证日期 ${c.riaaCertDate}` : ''}`;
        commercialTiles.push(tile(
          true,
          'RIAA 认证',
          escapeHtml(c.riaaAward),
          '',
          escapeHtml(riaaSubParts.join(' · ')),
          c.riaaUnits >= 10000000 ? 'sub-accent' : '',
          tip
        ));
      }

      if (c.riajUnits != null && c.riajUnits > 0 && c.riajAward && (c.isJapaneseAlbum || (c.oriconPeak === 1 && !(c.riaaUnits > 0)))) {
        const yrMatch = String(c.riajCertDate || '').match(/(19|20)\d{2}/);
        const riajSubParts = [`日区 ${formatSalesZh(c.riajUnits)}`];
        if (yrMatch) riajSubParts.push(yrMatch[0]);
        const tip = `日本唱片协会 (RIAJ) 官方专辑认证：${c.riajAward}（${formatSalesZh(c.riajUnits)}）${c.riajCertDate ? ` · 认证日期 ${c.riajCertDate}` : ''}`;
        commercialTiles.push(tile(
          true,
          'RIAJ 认证',
          escapeHtml(c.riajAward),
          '',
          escapeHtml(riajSubParts.join(' · ')),
          c.riajUnits >= 1000000 ? 'sub-accent' : '',
          tip
        ));
      }

      const minSalesUnits = (th.minCmSalesMillions != null ? th.minCmSalesMillions : DEFAULT_THRESHOLDS.minCmSalesMillions) * 1000000;
      if (c.cmCspcTotal != null && c.cmCspcTotal > 0) {
        const pass = c.cmCspcTotal >= minSalesUnits;
        const parts = formatSalesZhParts(c.cmCspcTotal);
        const sub = c.cmPureSales ? `CSPC · 实销 ${formatSalesZh(c.cmPureSales)}` : 'ChartMasters CSPC';
        commercialTiles.push(tile(pass, 'CM 全球销量', parts.val, parts.unit, sub));
      } else if (c.cmPureSales != null && c.cmPureSales > 0) {
        const pass = c.cmPureSales >= minSalesUnits;
        const parts = formatSalesZhParts(c.cmPureSales);
        commercialTiles.push(tile(pass, 'CM 全球实销', parts.val, parts.unit, 'ChartMasters 纯销'));
      } else if (c.certifiedSalesUnits != null && c.certifiedSalesUnits > 0 && Boolean(th.showCertifiedSalesFallback)) {
        const pass = c.certifiedSalesUnits >= minSalesUnits;
        const parts = formatSalesZhParts(c.certifiedSalesUnits);
        const subParts = [];
        if (c.certifiedUsAward) subParts.push(c.certifiedUsAward);
        if (c.certifiedSalesRegions) subParts.push(`${c.certifiedSalesRegions} 国认证`);
        const sub = subParts.length > 0 ? subParts.join(' · ') : '维基官方认证';
        const hasBreakdown = Array.isArray(c.certifiedSalesBreakdown) && c.certifiedSalesBreakdown.length > 0;
        commercialTiles.push(tile(
          pass,
          '全球认证销量',
          parts.val,
          parts.unit,
          sub,
          '',
          hasBreakdown ? '点击展开/收起各国家/地区官方认证明细' : '基于维基百科官方唱片认证折算（可同步 ChartMasters 覆盖为精确 CSPC）',
          hasBreakdown ? { action: 'toggle-cert', isOpen: certBreakdownExpanded } : {}
        ));
      }

    }

    // Live album-level streaming & HDD (shown even if album has no critic record yet)
    if (lm && lm.spotify && lm.spotify.albumStreams > 0) {
      const sp = formatStreamsZhParts(lm.spotify.albumStreams);
      const sub = lm.spotify.albumDaily > 0
        ? `日增 +${formatStreamsZh(lm.spotify.albumDaily)}`
        : 'Spotify 累计流媒';
      commercialTiles.push(tile(
        true,
        'Spotify 专辑',
        sp.val,
        sp.unit,
        sub,
        '',
        `Spotify 专辑累计播放量与每日新增（来源 Kworb${lm.spotify.matchedAlbumName ? ` · ${lm.spotify.matchedAlbumName}` : ''}）`
      ));
    }

    if (lm && lm.hddWeekly && lm.hddWeekly.activity > 0) {
      const hw = lm.hddWeekly;
      const hp = formatWeeklyUnitsZhParts(hw.activity);
      const shortDate = hw.chartDate ? hw.chartDate.slice(5).replace('-', '/') : '';
      const parts = [`#${hw.rank}`];
      if (hw.changePct) parts.push(hw.changePct);
      if (hw.pureAlbums) parts.push(`纯销 ${formatWeeklyUnitsZhParts(hw.pureAlbums).val}${formatWeeklyUnitsZhParts(hw.pureAlbums).unit}`);
      else if (shortDate) parts.push(shortDate);
      commercialTiles.push(tile(
        true,
        'HDD 本周美区',
        hp.val,
        hp.unit,
        parts.join(' · '),
        '',
        `Hits Daily Double 本周美区 Top 50 预测总折算${shortDate ? `（${shortDate}）` : ''}`
      ));
    }

    if (lm && lm.hddYtd && lm.hddYtd.activity > 0) {
      const hy = lm.hddYtd;
      const yp = formatSalesZhParts(hy.activity);
      const parts = [`YTD #${hy.rank}`];
      if (hy.pureAlbums) parts.push(`纯销 ${formatSalesZh(hy.pureAlbums)}`);
      commercialTiles.push(tile(
        true,
        'HDD 年度美区',
        yp.val,
        yp.unit,
        parts.join(' · '),
        '',
        `Hits Daily Double 年度美区 Top 50 累计折算销量${hy.chartDate ? `（截至 ${hy.chartDate}）` : ''}`
      ));
    }

    const formatLiveRankMoveZh = (item) => {
      if (!item) return '';
      if (item.changeType === 'up' && item.change > 0) return `↑${item.change}`;
      if (item.changeType === 'down' && item.change < 0) return `↓${Math.abs(item.change)}`;
      if (item.changeType === 'new') return '新进';
      return '持平';
    };

    if (lm && lm.appleMusicUsAlbumRealtime && lm.appleMusicUsAlbumRealtime.rank > 0) {
      const amAlbRt = lm.appleMusicUsAlbumRealtime;
      const subParts = ['实时', formatLiveRankMoveZh(amAlbRt)];
      commercialTiles.push(tile(
        true,
        'AM 美区专辑',
        `#${amAlbRt.rank}`,
        '',
        escapeHtml(subParts.filter(Boolean).join(' · ')),
        amAlbRt.rank === 1 ? 'sub-accent' : '',
        `Apple Music 美区实时专辑榜 Top 200 #${amAlbRt.rank}${amAlbRt.updatedLabel ? `（${amAlbRt.updatedLabel}）` : ''}`
      ));
    }

    if (lm && lm.appleMusicGlobalAlbumDaily && lm.appleMusicGlobalAlbumDaily.rank > 0) {
      const amAlbDay = lm.appleMusicGlobalAlbumDaily;
      let sub = `峰 #${amAlbDay.peak} · 在榜 ${amAlbDay.days} 天`;
      if (amAlbDay.usRank > 0) sub = `美区 #${amAlbDay.usRank} · 在榜 ${amAlbDay.days} 天`;
      else if (amAlbDay.peak === 1 && amAlbDay.daysAtPeak > 0) sub = `日冠 ${amAlbDay.daysAtPeak} 天 · 在榜 ${amAlbDay.days} 天`;
      const tipParts = [`Apple Music 全球专辑日榜 Top 200 #${amAlbDay.rank}`];
      const mv = formatLiveRankMoveZh(amAlbDay);
      if (mv) tipParts.push(mv);
      if (amAlbDay.usRank > 0) tipParts.push(`当日美区 #${amAlbDay.usRank}`);
      tipParts.push(`峰 #${amAlbDay.peak}${amAlbDay.daysAtPeak > 0 ? ` (x${amAlbDay.daysAtPeak})` : ''} · 在榜 ${amAlbDay.days} 天`);
      if (amAlbDay.chartDate) tipParts.push(amAlbDay.chartDate);
      commercialTiles.push(tile(
        true,
        'AM 全球专辑日榜',
        `#${amAlbDay.rank}`,
        '',
        escapeHtml(sub),
        amAlbDay.rank === 1 ? 'sub-accent' : '',
        tipParts.join(' · ')
      ));
    }

    // Track/Single-level Charts & Streaming (strictly separated into Single Card)
    if (ta && ta.hot100Run && ta.hot100Run.peak > 0) {
      const hr = ta.hot100Run;
      const hasChart = Array.isArray(hr.points) && hr.points.length >= 2;
      const sub = hr.weeksAtNo1 > 0
        ? `夺冠 ${hr.weeksAtNo1} 周 · 在榜 ${hr.totalWeeks} 周`
        : `在榜 ${hr.totalWeeks} 周${hasChart ? ' · 走势' : ''}`;
      singleTiles.push(tile(
        true,
        'Hot 100 周榜',
        `#${hr.peak}`,
        '',
        sub,
        hr.peak === 1 ? 'sub-accent' : '',
        hasChart ? '点击展开/收起 Billboard Hot 100 历史周榜走势图' : 'Billboard Hot 100 历史最高位次',
        hasChart ? { action: 'toggle-singlechart:hot100', isOpen: activeSingleChart === 'hot100' } : {}
      ));
    }

    if (lm && lm.ukSinglesRun && lm.ukSinglesRun.peak > 0) {
      const ur = lm.ukSinglesRun;
      const hasChart = Array.isArray(ur.points) && ur.points.length >= 2;
      const sub = ur.weeksAtNo1 > 0
        ? `夺冠 ${ur.weeksAtNo1} 周 · 在榜 ${ur.totalWeeks} 周`
        : `在榜 ${ur.totalWeeks} 周${hasChart ? ' · 走势' : ''}`;
      singleTiles.push(tile(
        true,
        'UK 英国周榜',
        `#${ur.peak}`,
        '',
        sub,
        ur.peak === 1 ? 'sub-accent' : '',
        hasChart ? '点击展开/收起英国官方单曲榜 (OCC) 历史周榜走势图' : 'UK Official Singles Chart 历史最高位次',
        hasChart ? { action: 'toggle-singlechart:uk', isOpen: activeSingleChart === 'uk' } : {}
      ));
    }

    const spoDailyLive = lm && lm.spotifyDailyRun && lm.spotifyDailyRun.peak > 0 ? lm.spotifyDailyRun : null;
    const spoDailyOff = ta && ta.spotifyDaily && ta.spotifyDaily.peak > 0 ? ta.spotifyDaily : null;
    if (spoDailyLive || spoDailyOff) {
      const peak = (spoDailyLive && spoDailyOff)
        ? Math.min(spoDailyLive.peak, spoDailyOff.peak)
        : (spoDailyLive ? spoDailyLive.peak : spoDailyOff.peak);
      const totalDays = Math.max(spoDailyLive ? (spoDailyLive.totalDays || 0) : 0, spoDailyOff ? (spoDailyOff.totalDays || 0) : 0);
      const daysAtPeak = Math.max(spoDailyLive ? (spoDailyLive.daysAtPeak || 0) : 0, spoDailyOff ? (spoDailyOff.daysAtPeak || 0) : 0);
      const peakStreams = Math.max(spoDailyLive ? (spoDailyLive.peakStreams || 0) : 0, spoDailyOff ? (spoDailyOff.peakStreams || 0) : 0);
      const hasChart = Boolean(spoDailyLive && Array.isArray(spoDailyLive.points) && spoDailyLive.points.length >= 2);
      const isWeeklyArc = Boolean(spoDailyLive && spoDailyLive.granularity === 'weekly');

      let sub = `在榜 ${totalDays} 天`;
      if (peak === 1 && daysAtPeak > 0) {
        sub = `日冠 ${daysAtPeak} 天 · 在榜 ${totalDays} 天`;
      } else if (peakStreams > 0) {
        sub = `在榜 ${totalDays} 天 · 峰 ${formatStreamsZh(peakStreams)}`;
      }
      singleTiles.push(tile(
        true,
        'Spotify 全球日榜',
        `#${peak}`,
        '',
        sub,
        peak === 1 ? 'sub-accent' : '',
        hasChart
          ? (isWeeklyArc ? '点击展开/收起 Spotify 全球榜历史走势图（长青曲目按周归档）' : '点击展开/收起 Spotify 全球日榜 Top 200 历史走势图（含单日流媒）')
          : 'Spotify Global Daily Top 200 历史峰值与在榜天数',
        hasChart ? { action: 'toggle-singlechart:spoDaily', isOpen: activeSingleChart === 'spoDaily' } : {}
      ));
    }

    if (lm && lm.appleMusicUsSongRealtime && lm.appleMusicUsSongRealtime.rank > 0) {
      const amSongRt = lm.appleMusicUsSongRealtime;
      const subParts = ['实时', formatLiveRankMoveZh(amSongRt)];
      singleTiles.push(tile(
        true,
        'AM 美区实时',
        `#${amSongRt.rank}`,
        '',
        escapeHtml(subParts.filter(Boolean).join(' · ')),
        amSongRt.rank === 1 ? 'sub-accent' : '',
        `Apple Music 美区实时单曲榜 Top 200 #${amSongRt.rank}${amSongRt.updatedLabel ? `（${amSongRt.updatedLabel}）` : ''}`
      ));
    }

    if (lm && lm.appleMusicGlobalSongDaily && lm.appleMusicGlobalSongDaily.rank > 0) {
      const amSongDay = lm.appleMusicGlobalSongDaily;
      let sub = `峰 #${amSongDay.peak} · 在榜 ${amSongDay.days} 天`;
      if (amSongDay.usRank > 0) sub = `美区 #${amSongDay.usRank} · 在榜 ${amSongDay.days} 天`;
      else if (amSongDay.peak === 1 && amSongDay.daysAtPeak > 0) sub = `日冠 ${amSongDay.daysAtPeak} 天 · 在榜 ${amSongDay.days} 天`;
      const tipParts = [`Apple Music 全球单曲日榜 Top 200 #${amSongDay.rank}`];
      const mv = formatLiveRankMoveZh(amSongDay);
      if (mv) tipParts.push(mv);
      if (amSongDay.usRank > 0) tipParts.push(`当日美区 #${amSongDay.usRank}`);
      tipParts.push(`峰 #${amSongDay.peak}${amSongDay.daysAtPeak > 0 ? ` (x${amSongDay.daysAtPeak})` : ''} · 在榜 ${amSongDay.days} 天`);
      if (amSongDay.chartDate) tipParts.push(amSongDay.chartDate);
      singleTiles.push(tile(
        true,
        'AM 全球日榜',
        `#${amSongDay.rank}`,
        '',
        escapeHtml(sub),
        amSongDay.rank === 1 ? 'sub-accent' : '',
        tipParts.join(' · ')
      ));
    }

    const formatMelonMoveZh = formatLiveRankMoveZh;

    // Melon live realtime (TOP100 / HOT100) & daily charts (backend already gates Korean tracks)
    if (lm && lm.melonRealtime && lm.melonRealtime.rank > 0) {
      const mrLive = lm.melonRealtime;
      const isHot = mrLive.chartType === 'HOT100';
      const subParts = [isHot ? 'HOT100' : 'TOP100', formatMelonMoveZh(mrLive)];
      if (mrLive.chartTime) subParts.push(mrLive.chartTime);
      singleTiles.push(tile(
        true,
        'Melon 实时',
        `#${mrLive.rank}`,
        '',
        escapeHtml(subParts.filter(Boolean).join(' · ')),
        mrLive.rank === 1 ? 'sub-accent' : '',
        `韩国 Melon ${isHot ? 'HOT100 新曲实时榜' : 'TOP100 实时榜'} #${mrLive.rank}${mrLive.chartDate || mrLive.chartTime ? `（${[mrLive.chartDate, mrLive.chartTime].filter(Boolean).join(' ')}）` : ''}`
      ));
    }

    if (lm && lm.melonDaily && lm.melonDaily.rank > 0) {
      const mdLive = lm.melonDaily;
      const subParts = [];
      if (mdLive.chartDate) subParts.push(mdLive.chartDate);
      subParts.push(formatMelonMoveZh(mdLive));
      singleTiles.push(tile(
        true,
        'Melon 日榜',
        `#${mdLive.rank}`,
        '',
        escapeHtml(subParts.filter(Boolean).join(' · ')),
        mdLive.rank === 1 ? 'sub-accent' : '',
        `韩国 Melon 日榜 Top 100 #${mdLive.rank}${mdLive.chartDate ? `（${mdLive.chartDate}）` : ''}`
      ));
    }

    // Melon historical charts (Korean songs only: weekly preferred, monthly fallback for pre-2008 classics)
    if (ta && ta.isKoreanTrack) {
      if (ta.melonWeeklyRun && ta.melonWeeklyRun.peak > 0) {
        const wr = ta.melonWeeklyRun;
        const hasChart = Array.isArray(wr.points) && wr.points.length >= 2;
        const sub = wr.weeksAtNo1 > 0
          ? `夺冠 ${wr.weeksAtNo1} 周 · 在榜 ${wr.totalWeeks} 周`
          : `在榜 ${wr.totalWeeks} 周${hasChart ? ' · 走势' : ''}`;
        singleTiles.push(tile(
          true,
          'Melon 周榜',
          `#${wr.peak}`,
          '',
          sub,
          wr.peak === 1 ? 'sub-accent' : '',
          hasChart ? '点击展开/收起韩国 Melon 历史周榜走势图' : '韩国 Melon 历史周榜最高位次',
          hasChart ? { action: 'toggle-singlechart:melon', isOpen: activeSingleChart === 'melon' } : {}
        ));
      } else if (ta.melonMonthlyRun && ta.melonMonthlyRun.peak > 0) {
        const mr = ta.melonMonthlyRun;
        const hasChart = Array.isArray(mr.points) && mr.points.length >= 2;
        const sub = mr.monthsAtNo1 > 0
          ? `月冠 ${mr.monthsAtNo1} 月 · 在榜 ${mr.totalMonths} 月`
          : `在榜 ${mr.totalMonths} 月${hasChart ? ' · 走势' : ''}`;
        singleTiles.push(tile(
          true,
          'Melon 月榜',
          `#${mr.peak}`,
          '',
          sub,
          mr.peak === 1 ? 'sub-accent' : '',
          hasChart ? '点击展开/收起韩国 Melon 月榜历史走势图' : '韩国 Melon 月榜历史最高位次',
          hasChart ? { action: 'toggle-singlechart:melon', isOpen: activeSingleChart === 'melon' } : {}
        ));
      }
      if (Array.isArray(ta.melonYearEndRanks) && ta.melonYearEndRanks.length > 0) {
        const sortedMelonYe = [...ta.melonYearEndRanks].sort((a, b) => a.rank - b.rank || a.year - b.year);
        const best = sortedMelonYe[0];
        const byYear = [...ta.melonYearEndRanks].sort((a, b) => a.year - b.year);
        const hasMultiYear = byYear.length >= 2;
        const sub = byYear.length === 1
          ? `${best.year} 年终榜`
          : byYear.length <= 2
            ? byYear.map(x => `${x.year} #${x.rank}`).join(' · ')
            : `${best.year} 年最佳 · 上榜 ${byYear.length} 年`;
        const tip = `${hasMultiYear ? '点击展开/收起折线图 · ' : ''}韩国 Melon 历年年终 Top 100：${byYear.map(x => `${x.year} #${x.rank}`).join(' / ')}`;
        singleTiles.push(tile(
          true,
          'Melon 年终',
          `#${best.rank}`,
          '',
          sub,
          best.rank === 1 ? 'sub-accent' : '',
          tip,
          hasMultiYear ? { action: 'toggle-singleye:melonYe', isOpen: activeSingleYearEndChart === 'melonYe' } : {}
        ));
      }
    }

    // Oricon #1 weekly single (cross-border: covers J-Pop & K-Pop Japanese releases)
    if (ta && ta.oriconSingleNo1) {
      const os = ta.oriconSingleNo1;
      const oParts = [];
      if (os.weeksAtNo1 > 0) oParts.push(`夺冠 ${os.weeksAtNo1} 周`);
      if (os.peakWeeklySales > 0) {
        const owp = formatWeeklyUnitsZhParts(os.peakWeeklySales);
        oParts.push(`周销 ${owp.val}${owp.unit}`);
      }
      singleTiles.push(tile(
        true,
        'Oricon 单曲榜',
        '#1',
        '',
        oParts.length > 0 ? oParts.join(' · ') : '日本公信榜周冠',
        'sub-accent',
        `日本 Oricon 单曲周榜冠军${os.firstDate ? `（首冠 ${os.firstDate}）` : ''}`
      ));
    }

    // Billboard Japan Hot 100 historical charts (Japanese songs only)
    if (ta && ta.isJapaneseTrack) {
      if (ta.bbJapanRun && ta.bbJapanRun.peak > 0) {
        const jr = ta.bbJapanRun;
        const hasChart = Array.isArray(jr.points) && jr.points.length >= 2;
        const sub = jr.weeksAtNo1 > 0
          ? `夺冠 ${jr.weeksAtNo1} 周 · 在榜 ${jr.totalWeeks} 周`
          : `在榜 ${jr.totalWeeks} 周${hasChart ? ' · 走势' : ''}`;
        singleTiles.push(tile(
          true,
          'Billboard Japan',
          `#${jr.peak}`,
          '',
          sub,
          jr.peak === 1 ? 'sub-accent' : '',
          hasChart ? '点击展开/收起 Billboard Japan Hot 100 历史周榜走势图' : 'Billboard Japan Hot 100 历史最高位次',
          hasChart ? { action: 'toggle-singlechart:bbJapan', isOpen: activeSingleChart === 'bbJapan' } : {}
        ));
      }
      if (Array.isArray(ta.bbJapanYearEndRanks) && ta.bbJapanYearEndRanks.length > 0) {
        const sortedBbjYe = [...ta.bbJapanYearEndRanks].sort((a, b) => a.rank - b.rank || a.year - b.year);
        const best = sortedBbjYe[0];
        const byYear = [...ta.bbJapanYearEndRanks].sort((a, b) => a.year - b.year);
        const hasMultiYear = byYear.length >= 2;
        const sub = byYear.length === 1
          ? `${best.year} 年终榜`
          : byYear.length <= 2
            ? byYear.map(x => `${x.year} #${x.rank}`).join(' · ')
            : `${best.year} 年最佳 · 上榜 ${byYear.length} 年`;
        const tip = `${hasMultiYear ? '点击展开/收起折线图 · ' : ''}Billboard Japan Hot 100 历年年终榜：${byYear.map(x => `${x.year} #${x.rank}`).join(' / ')}`;
        singleTiles.push(tile(
          true,
          'BB Japan 年终',
          `#${best.rank}`,
          '',
          sub,
          best.rank === 1 ? 'sub-accent' : '',
          tip,
          hasMultiYear ? { action: 'toggle-singleye:bbJapanYe', isOpen: activeSingleYearEndChart === 'bbJapanYe' } : {}
        ));
      }
    }

    if (lm && lm.spotify && lm.spotify.trackStreams > 0) {
      const sp = formatStreamsZhParts(lm.spotify.trackStreams);
      const sub = lm.spotify.trackDaily > 0
        ? `日增 +${formatStreamsZh(lm.spotify.trackDaily)}`
        : '本曲累计流媒';
      singleTiles.push(tile(
        true,
        'Spotify 单曲',
        sp.val,
        sp.unit,
        sub,
        '',
        `当前播放单曲 Spotify 累计播放量与日增（来源 Kworb${lm.spotify.matchedTrackName ? ` · ${lm.spotify.matchedTrackName}` : ''}）`
      ));
    }

    if (ta) {
      if (Array.isArray(ta.hot100YearEndRanks) && ta.hot100YearEndRanks.length > 0) {
        const sortedH100 = [...ta.hot100YearEndRanks].sort((a, b) => a.rank - b.rank || a.year - b.year);
        const best = sortedH100[0];
        const byYear = [...ta.hot100YearEndRanks].sort((a, b) => a.year - b.year);
        const hasMultiYear = byYear.length >= 2;
        const sub = byYear.length === 1
          ? `${best.year} 单曲年榜`
          : byYear.length <= 2
            ? byYear.map(x => `${x.year} #${x.rank}`).join(' · ')
            : `${best.year} 年最佳 · 上榜 ${byYear.length} 年`;
        const tip = `${hasMultiYear ? '点击展开/收起折线图 · ' : ''}本曲 Billboard Hot 100 年终榜：${byYear.map(x => `${x.year} #${x.rank}`).join(' / ')}`;
        singleTiles.push(tile(
          true,
          'Hot 100 年终',
          `#${best.rank}`,
          '',
          sub,
          best.rank === 1 ? 'sub-accent' : '',
          tip,
          hasMultiYear ? { action: 'toggle-singleye:hot100ye', isOpen: activeSingleYearEndChart === 'hot100ye' } : {}
        ));
      }

      if (Array.isArray(ta.ifpiSingleRanks) && ta.ifpiSingleRanks.length > 0) {
        const sortedIfpiS = [...ta.ifpiSingleRanks].sort((a, b) => a.rank - b.rank || a.year - b.year);
        const best = sortedIfpiS[0];
        const byYear = [...ta.ifpiSingleRanks].sort((a, b) => a.year - b.year);
        const hasMultiYear = byYear.length >= 2;
        const subParts = byYear.length === 1
          ? [`${best.year} 全球单曲`, ...(best.units ? [best.units] : [])]
          : [byYear.slice(0, 2).map(x => `${x.year} #${x.rank}`).join(' · ')];
        const tip = `${hasMultiYear ? '点击展开/收起折线图 · ' : ''}本曲 IFPI 官方全球单曲年榜：${byYear.map(x => `${x.year} #${x.rank}${x.units ? ` (${x.units})` : ''}`).join(' / ')}`;
        singleTiles.push(tile(
          true,
          'IFPI 全球单曲',
          `#${best.rank}`,
          '',
          escapeHtml(subParts.join(' · ')),
          best.rank === 1 ? 'sub-accent' : '',
          tip,
          hasMultiYear ? { action: 'toggle-singleye:ifpiSingle', isOpen: activeSingleYearEndChart === 'ifpiSingle' } : {}
        ));
      }
    }

    // Subtle album-color echo on the primary honor chip (borderless Lossless style)
    if (honors.length > 0 && !honors[0].cls) {
      honors[0].cls = 'tint';
    }

    // Honors strip render
    const strip = $('honorsStrip');
    if (honors.length > 0) {
      strip.innerHTML = honors.map(h => `<span class="honor-pill ${h.cls}">${escapeHtml(h.text)}</span>`).join('');
      strip.classList.remove('hidden');
    } else {
      strip.innerHTML = '';
      strip.classList.add('hidden');
    }

    // Filter tiles according to highlight threshold
    const visibleCriticTiles = showHiddenCritics ? criticTiles : criticTiles.filter(t => t.pass);
    const visibleCommTiles = showHiddenCritics ? commercialTiles : commercialTiles.filter(t => t.pass);
    const hiddenCriticCount = criticTiles.filter(t => !t.pass).length;
    const hiddenCommCount = commercialTiles.filter(t => !t.pass).length;
    const hiddenCount = hiddenCriticCount + hiddenCommCount;

    if (isLoading && visibleCriticTiles.length === 0) {
      $('scoresGrid').innerHTML = Array(4).fill(
        `<div class="score-tile"><div class="skeleton-bar sm"></div><div class="skeleton-bar lg"></div><div class="skeleton-bar xs"></div></div>`
      ).join('');
    } else {
      const hasOddCriticTail = visibleCriticTiles.length === 1 || (visibleCriticTiles.length % 2 === 1 && visibleCriticTiles.length >= 3);
      $('scoresGrid').innerHTML = visibleCriticTiles
        .map((t, idx) => renderTileHtml(t, hasOddCriticTail && idx === visibleCriticTiles.length - 1))
        .join('');
    }

    const commCard = $('commercialCard');
    const commGrid = $('commercialGrid');
    if (commCard && commGrid) {
      if (visibleCommTiles.length > 0) {
        const hasOddCommTail = visibleCommTiles.length === 1 || (visibleCommTiles.length % 2 === 1 && visibleCommTiles.length >= 3);
        commGrid.innerHTML = visibleCommTiles
          .map((t, idx) => renderTileHtml(t, hasOddCommTail && idx === visibleCommTiles.length - 1))
          .join('');
        commCard.classList.remove('hidden');
        renderBb200Chart(c && c.bb200Run);
        renderYearEndRankChart(c, ta, 'yearEndChartCard', activeYearEndChart);
        renderCertBreakdown(c);
      } else {
        commGrid.innerHTML = '';
        commCard.classList.add('hidden');
        renderBb200Chart(null);
        renderYearEndRankChart(null, null, 'yearEndChartCard', null);
        renderCertBreakdown(null);
      }
    }

    const singleCard = $('singleCard');
    const singleGrid = $('singleGrid');
    let hasSingleAwards = false;
    if (singleCard && singleGrid) {
      hasSingleAwards = renderSingleAwardsPanel(ta, th, singleTiles.length > 0);
      if (singleTiles.length > 0 || hasSingleAwards) {
        const hasOddSingleTail = singleTiles.length === 1 || (singleTiles.length % 2 === 1 && singleTiles.length >= 3);
        singleGrid.innerHTML = singleTiles
          .map((t, idx) => renderTileHtml(t, hasOddSingleTail && idx === singleTiles.length - 1))
          .join('');
        singleCard.classList.remove('hidden');
        renderSingleTrajectoryChart(ta, lm);
        renderYearEndRankChart(c, ta, 'singleYearEndChartCard', activeSingleYearEndChart);
      } else {
        singleGrid.innerHTML = '';
        singleCard.classList.add('hidden');
        renderSingleTrajectoryChart(null, null);
        renderYearEndRankChart(null, null, 'singleYearEndChartCard', null);
      }
    }

    // 2010s Decade publication lists (15 major outlets)
    const decRows = (c && Array.isArray(c.decade2010sLists) ? c.decade2010sLists : [])
      .filter(item => showHiddenCritics || item.rank <= th.maxAoty2010sRank);
    const decBox = $('decadeListsBox');
    const decSumEl = $('decadeListsSummary');
    if (decBox && decSumEl) {
      const DEC_COLLAPSED = 4;
      if (decRows.length > 0) {
        const canExpandDec = decRows.length > DEC_COLLAPSED;
        decSumEl.classList.toggle('expandable', canExpandDec);
        decSumEl.dataset.canExpand = canExpandDec ? '1' : '0';
        const expandHint = canExpandDec
          ? `<span class="ye-expand-hint">${decadeListsExpanded ? '收起' : `全部 ${decRows.length} 刊`}</span>`
          : '';
        decSumEl.innerHTML = `<span class="ye-head">2010s 媒体十年榜</span>${expandHint}`;

        const shownDec = decadeListsExpanded ? decRows : decRows.slice(0, DEC_COLLAPSED);
        const decDetailsEl = $('decadeListsDetails');
        decDetailsEl.innerHTML = shownDec.map(r => {
          const cls = r.rank === 1 ? 'top1' : (r.rank <= 10 ? 'top10' : '');
          return `<div class="ye-row ${cls}">
            <span class="ye-pub">${escapeHtml(r.publication)}</span>
            <span class="ye-year">10s</span>
            <span class="ye-rank">#${r.rank}</span>
          </div>`;
        }).join('');
        decDetailsEl.classList.remove('hidden');
        decBox.classList.remove('hidden');
      } else {
        decSumEl.classList.remove('expandable');
        decSumEl.dataset.canExpand = '0';
        decBox.classList.add('hidden');
      }
    }

    // Year-end section (clean rows)
    const mediaLists = (c && Array.isArray(c.yearEndLists) ? c.yearEndLists : [])
      .filter(item => showHiddenCritics || item.rank <= th.maxYearEndRank);

    const yeRows = [];
    if (c && c.aotyYearEndRank && (showHiddenCritics || c.aotyYearEndRank <= th.maxYearEndRank)) {
      yeRows.push({ pub: 'AOTY 年终', year: c.aotyYearEndYear, rank: c.aotyYearEndRank });
    }
    if (c && c.mtcYearEndRank && (showHiddenCritics || c.mtcYearEndRank <= th.maxYearEndRank)) {
      yeRows.push({ pub: 'Metacritic 年终', year: c.mtcYearEndYear, rank: c.mtcYearEndRank });
    }
    mediaLists.forEach(m => yeRows.push({ pub: m.publication, year: m.year, rank: m.rank }));

    const COLLAPSED = 4;
    const yeBox = $('yearEndBox');
    const yeSumEl = $('yearEndSummary');
    if (yeRows.length > 0) {
      const canExpand = yeRows.length > COLLAPSED;
      yeSumEl.classList.toggle('expandable', canExpand);
      yeSumEl.dataset.canExpand = canExpand ? '1' : '0';
      const expandHint = canExpand
        ? `<span class="ye-expand-hint">${yearEndExpanded ? '收起' : `全部 ${yeRows.length} 项`}</span>`
        : '';
      yeSumEl.innerHTML = `<span class="ye-head">年终榜单</span>${expandHint}`;

      const shownRows = yearEndExpanded ? yeRows : yeRows.slice(0, COLLAPSED);
      const detailsEl = $('yearEndDetails');
      detailsEl.innerHTML = shownRows.map(r => {
        const cls = r.rank === 1 ? 'top1' : (r.rank <= 10 ? 'top10' : '');
        return `<div class="ye-row ${cls}">
          <span class="ye-pub">${escapeHtml(r.pub)}</span>
          <span class="ye-year">${r.year || ''}</span>
          <span class="ye-rank">#${r.rank}</span>
        </div>`;
      }).join('');
      detailsEl.classList.remove('hidden');
      yeBox.classList.remove('hidden');
    } else {
      yeSumEl.classList.remove('expandable');
      yeSumEl.dataset.canExpand = '0';
      yeBox.classList.add('hidden');
    }

    const hasGrammy = Boolean(c && ((c.grammyWins || 0) > 0 || (th.showGrammyNominations !== false && (c.grammyNominations || 0) > 0)));
    renderGrammyCard(c, th);

    const hasGma = Boolean(c && ((c.gmaWins || 0) > 0 || (th.showGmaNominations !== false && (c.gmaNominations || 0) > 0)));
    renderGmaCard(c, th);

    const hasKrAwards = renderRegionalAwardCard({
      region: 'kr',
      cardId: 'krAwardsCard',
      panelId: 'krAwardsPanel',
      tagId: 'krAwardsTag',
      action: 'toggle-kr-awards',
      wins: c && c.krAwardWins,
      noms: c && c.krAwardNominations,
      entries: c && c.krAwardEntries,
      showNoms: th.showEastAsianAwardNominations !== false,
      expanded: krAwardsExpanded,
      defaultSub: 'KMA / MMA / MAMA / 金唱片',
      defaultNomSub: '韩国官方奖项入围'
    });

    const hasJpAwards = renderRegionalAwardCard({
      region: 'jp',
      cardId: 'jpAwardsCard',
      panelId: 'jpAwardsPanel',
      tagId: 'jpAwardsTag',
      action: 'toggle-jp-awards',
      wins: c && c.jpAwardWins,
      noms: c && c.jpAwardNominations,
      entries: c && c.jpAwardEntries,
      showNoms: th.showEastAsianAwardNominations !== false,
      expanded: jpAwardsExpanded,
      defaultSub: 'CD 店大赏 / 日本唱片大赏 / MAJ',
      defaultNomSub: '日本官方奖项入赏/入围'
    });

    const hasCriticVisible = visibleCriticTiles.length > 0 || hasRs500 || decRows.length > 0 || yeRows.length > 0;
    const hasOtherCards = visibleCommTiles.length > 0 || singleTiles.length > 0 || hasSingleAwards || hasGrammy || hasGma || hasKrAwards || hasJpAwards;
    const showCriticsCard = hasCriticVisible || hiddenCriticCount > 0 || (isLoading && !hasOtherCards);

    const criticsCardEl = $('criticsCard');
    if (criticsCardEl) {
      criticsCardEl.classList.toggle('hidden', !showCriticsCard);
    }

    // Footer for toggling hidden below-threshold scores
    const footer = $('criticsFooter');
    if (showCriticsCard && hiddenCount > 0) {
      $('btnToggleHidden').textContent = showHiddenCritics
        ? '收起'
        : `显示其余 ${hiddenCount} 项`;
      footer.classList.remove('hidden');
    } else {
      footer.classList.add('hidden');
    }

    $('noCriticsHint').classList.toggle('hidden', !showCriticsCard || isLoading || hasCriticVisible || hiddenCriticCount > 0 || hasOtherCards);

    // Fallback utility buttons in #sourcesRow when #criticsCard is hidden
    const fbToggleBtn = $('btnFallbackToggleHidden');
    const fbClipBtn = $('btnFallbackClipGrab');
    const fbRematchBtn = $('btnFallbackRematch');
    const showFallbackActions = !showCriticsCard;
    if (fbToggleBtn) {
      const showFbToggle = showFallbackActions && hiddenCommCount > 0;
      fbToggleBtn.classList.toggle('hidden', !showFbToggle);
      if (showFbToggle) {
        fbToggleBtn.textContent = showHiddenCritics ? '收起' : `显示其余 ${hiddenCommCount} 项`;
      }
    }
    if (fbClipBtn) fbClipBtn.classList.toggle('hidden', !showFallbackActions);
    if (fbRematchBtn) fbRematchBtn.classList.toggle('hidden', !showFallbackActions);

    const hasAnySourceLink = hasWiki || hasMb || hasRym || hasAoty || hasCm || hasRiaa || hasKworb || hasSpoDaily || hasUk || hasHdd || hasMelon;
    if (sourcesRow) {
      sourcesRow.classList.toggle('hidden', !(hasAnySourceLink || showFallbackActions));
    }

    // Apply user-configured + mainstream-pop-prioritized section ordering via CSS flexbox `order`
    const effOrder = resolveEffectiveSectionOrder(
      effSettings,
      effNp,
      c,
      lm,
      ta,
      visibleCommTiles.length > 0,
      singleTiles.length > 0 || hasSingleAwards
    );
    applySectionOrder(effOrder);
  }

  function updateSliderTrack(val) {
    const pct = Math.max(0, Math.min(100, (Number(val || 0) / 10) * 100));
    $('myScoreSlider').style.setProperty('--slider-pct', `${pct.toFixed(1)}%`);
  }

  function renderMyRating(model) {
    const entry = ratingTarget === 'album' ? model.albumRating : model.trackRating;
    const scoreNum = $('myScoreNum');
    const slider = $('myScoreSlider');
    const clearBtn = $('btnScoreClear');
    const noteInput = $('myNoteInput');

    scoreNum.classList.remove('tier-gold', 'tier-green', 'tier-blue');

    if (entry && entry.score != null) {
      scoreNum.textContent = Number(entry.score).toFixed(1);
      slider.value = entry.score;
      updateSliderTrack(entry.score);
      clearBtn.classList.remove('hidden');
      if (entry.score >= 9.0) scoreNum.classList.add('tier-gold');
      else if (entry.score >= 8.0) scoreNum.classList.add('tier-green');
      else if (entry.score >= 7.0) scoreNum.classList.add('tier-blue');
    } else {
      scoreNum.textContent = '—';
      slider.value = 8.0;
      updateSliderTrack(0);
      clearBtn.classList.add('hidden');
    }

    if (document.activeElement !== noteInput) {
      noteInput.value = (entry && entry.note) || '';
      noteInput.placeholder = ratingTarget === 'album'
        ? '写一句这张专辑的听感短评，回车保存…'
        : '写一句这首歌的听感短评，回车保存…';
    }

    // Compare user's album score against critic/community consensus
    const deltaEl = $('scoreDeltaPill');
    deltaEl.classList.remove('higher', 'lower');
    if (ratingTarget === 'album' && entry && entry.score != null && model.critics) {
      const c = model.critics;
      let refLabel = '';
      let refVal10 = null;
      if (c.metacriticScore != null) { refLabel = 'MTC'; refVal10 = c.metacriticScore / 10; }
      else if (c.aotyUserScore != null) { refLabel = 'AOTY'; refVal10 = c.aotyUserScore / 10; }
      else if (c.pitchforkScore != null) { refLabel = 'P4K'; refVal10 = c.pitchforkScore; }

      if (refVal10 != null) {
        const diff = Math.round((entry.score - refVal10) * 10) / 10;
        if (Math.abs(diff) < 0.05) {
          deltaEl.textContent = `与 ${refLabel} 持平`;
        } else if (diff > 0) {
          deltaEl.textContent = `比 ${refLabel} 高 ${diff.toFixed(1)}`;
          deltaEl.classList.add('higher');
        } else {
          deltaEl.textContent = `比 ${refLabel} 低 ${Math.abs(diff).toFixed(1)}`;
          deltaEl.classList.add('lower');
        }
        deltaEl.classList.remove('hidden');
      } else {
        deltaEl.classList.add('hidden');
      }
    } else {
      deltaEl.classList.add('hidden');
    }
  }

  function updateProgressBar(pos, dur) {
    const fill = $('miniProgressFill');
    const timesEl = $('progressTimes');
    if (!fill) return;
    if (dur && dur > 0) {
      const ratio = Math.max(0, Math.min(1, pos / dur));
      fill.style.transform = `scaleX(${ratio.toFixed(4)})`;
      if (timesEl) {
        const rem = Math.max(0, dur - pos);
        $('timeElapsed').textContent = formatTrackTime(pos);
        $('timeTotal').textContent = `−${formatTrackTime(rem)}`;
        timesEl.classList.remove('hidden');
      }
    } else {
      fill.style.transform = 'scaleX(0)';
      if (timesEl) timesEl.classList.add('hidden');
    }
  }

  function renderStats(stats, totalTracks) {
    const s = stats || {};
    const plays = s.trackPlayCount || 0;
    $('statTrackPlays').innerHTML = `${plays}<span class="unit">次</span>`;
    $('statTrackTime').textContent = formatDuration(s.trackListenSeconds || 0);
    $('statAlbumTime').textContent = formatDuration(s.albumListenSeconds || 0);

    const heard = s.albumTracksHeard || 0;
    const total = s.albumTotalTracks || totalTracks;
    $('statAlbumProgress').textContent = total ? `本专已听 ${heard} / ${total} 首` : `本专已听 ${heard} 首`;
    $('statTodayTime').textContent = `今日 ${formatDuration(s.todayListenSeconds || 0)}`;
    const barEl = $('albumListenBar');
    const fillEl = $('albumListenFill');
    if (barEl && fillEl) {
      if (total && total > 0) {
        const ratio = Math.max(0, Math.min(1, heard / total));
        fillEl.style.transform = `scaleX(${ratio.toFixed(4)})`;
        barEl.classList.remove('hidden');
      } else {
        barEl.classList.add('hidden');
      }
    }
  }

  function commitRating(scoreVal, noteVal) {
    if (demoMode) {
      const d = DEMO_ALBUMS[demoIndex];
      const obj = { score: scoreVal, note: noteVal };
      if (ratingTarget === 'album') d.albumRating = obj;
      else d.trackRating = obj;
      render();
      flashNoteSaved();
      return;
    }

    const np = appState.nowPlaying;
    if (!np || !np.isConnected) return;

    postHost('saveRating', {
      targetType: ratingTarget,
      targetKey: ratingTarget === 'album' ? np.albumKey : np.trackKey,
      title: np.title,
      artist: np.artist,
      album: np.album,
      score: scoreVal,
      note: noteVal
    });
    flashNoteSaved();
  }

  function flashNoteSaved() {
    const badge = $('noteSavedBadge');
    badge.classList.remove('hidden');
    setTimeout(() => badge.classList.add('hidden'), 1500);
  }

  function renderArchive() {
    if (!archiveData) return;
    const d = archiveData;
    const kpiEl = $('archiveKpis');
    kpiEl.innerHTML = `
      <div class="kpi-box"><div class="kpi-val">${formatDuration(d.totalListenSeconds)}</div><div class="kpi-lbl">累计聆听</div></div>
      <div class="kpi-box"><div class="kpi-val">${formatDuration(d.weekListenSeconds)}</div><div class="kpi-lbl">本周聆听</div></div>
      <div class="kpi-box"><div class="kpi-val">${d.ratedAlbumsCount + d.ratedTracksCount}</div><div class="kpi-lbl">已评分项</div></div>
    `;
    let subEl = $('archiveSubline');
    if (!subEl) {
      subEl = document.createElement('div');
      subEl.id = 'archiveSubline';
      subEl.className = 'archive-subline';
      kpiEl.insertAdjacentElement('afterend', subEl);
    }
    subEl.textContent = `今日 ${formatDuration(d.todayListenSeconds)} · 已听 ${d.uniqueTracksCount || 0} 首`;

    const listEl = $('archiveList');
    const q = (archiveQuery || '').trim().toLowerCase();
    const matchesQuery = (fields) => !q || fields.some(f => String(f || '').toLowerCase().includes(q));
    let rows = [];

    if (archiveTab === 'topTracks') {
      rows = (d.topTracks || [])
        .filter(t => matchesQuery([t.title, t.artist, t.album, t.userNote]))
        .map((t, idx) => `
        <div class="archive-row">
          <div class="archive-row-top">
            <div style="min-width:0">
              <div class="archive-title">${idx + 1}. ${escapeHtml(t.title)}</div>
              <div class="archive-sub">${escapeHtml(t.artist)}${t.album ? ' · ' + escapeHtml(t.album) : ''}</div>
            </div>
            <div class="archive-right">
              ${t.userScore != null ? `<span class="archive-score-pill">${t.userScore.toFixed(1)}</span>` : ''}
              <span class="archive-plays-pill">${t.playCount}次 · ${formatDuration(t.listenSeconds)}</span>
            </div>
          </div>
          ${t.userNote ? `<div class="archive-note">${escapeHtml(t.userNote)}</div>` : ''}
        </div>
      `);
    } else if (archiveTab === 'topAlbums') {
      rows = (d.topAlbums || [])
        .filter(a => matchesQuery([a.album, a.artist, a.userNote]))
        .map((a, idx) => `
        <div class="archive-row">
          <div class="archive-row-top">
            <div style="min-width:0">
              <div class="archive-title">${idx + 1}. ${escapeHtml(a.album)}</div>
              <div class="archive-sub">${escapeHtml(a.artist)} · ${a.playCount}曲次</div>
            </div>
            <div class="archive-right">
              ${a.userScore != null ? `<span class="archive-score-pill">${a.userScore.toFixed(1)}</span>` : ''}
              <span class="archive-plays-pill">${formatDuration(a.listenSeconds)}</span>
            </div>
          </div>
          ${a.userNote ? `<div class="archive-note">${escapeHtml(a.userNote)}</div>` : ''}
        </div>
      `);
    } else if (archiveTab === 'ratedAlbums') {
      rows = (d.ratedAlbums || [])
        .filter(a => matchesQuery([a.album, a.artist, a.userNote]))
        .map((a) => `
        <div class="archive-row">
          <div class="archive-row-top">
            <div style="min-width:0">
              <div class="archive-title">${escapeHtml(a.album)}</div>
              <div class="archive-sub">${escapeHtml(a.artist)} · ${formatDuration(a.listenSeconds)}</div>
            </div>
            <div class="archive-right">
              ${a.userScore != null ? `<span class="archive-score-pill">${a.userScore.toFixed(1)}</span>` : ''}
            </div>
          </div>
          ${a.userNote ? `<div class="archive-note">${escapeHtml(a.userNote)}</div>` : ''}
        </div>
      `);
    } else {
      rows = (d.ratedTracks || [])
        .filter(t => matchesQuery([t.title, t.artist, t.album, t.userNote]))
        .map((t) => `
        <div class="archive-row">
          <div class="archive-row-top">
            <div style="min-width:0">
              <div class="archive-title">${escapeHtml(t.title)}</div>
              <div class="archive-sub">${escapeHtml(t.artist)} · ${t.playCount}次</div>
            </div>
            <div class="archive-right">
              ${t.userScore != null ? `<span class="archive-score-pill">${t.userScore.toFixed(1)}</span>` : ''}
            </div>
          </div>
          ${t.userNote ? `<div class="archive-note">${escapeHtml(t.userNote)}</div>` : ''}
        </div>
      `);
    }

    listEl.innerHTML = rows.length > 0
      ? rows.join('')
      : '<div class="no-critics-hint" style="padding:36px 0;">暂无记录，播放并打分后会自动汇总于此</div>';
  }

  function escapeHtml(s) {
    return String(s || '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function openSettingsModal() {
    const s = appState.settings;
    const th = { ...DEFAULT_THRESHOLDS, ...(s.thresholds || {}) };
    setSegActive('setDockSide', s.dockSide || 'right');
    setSegActive('setTheme', s.theme || 'dark');
    editingSectionOrder = normalizeSectionOrder(s.sectionOrder);
    renderSectionOrderEditor();
    if ($('setPrioritizePopCommercial')) {
      $('setPrioritizePopCommercial').checked = s.prioritizeCommercialForMainstreamPop !== false;
    }
    $('thMtc').value = th.minMetacritic;
    $('thP4k').value = th.minPitchfork;
    $('thRs').value = th.minRollingStone;
    $('thSlant').value = th.minSlant;
    $('thRym').value = th.minRym;
    $('thAoty').value = th.minAotyUser;
    $('thMb').value = th.minMusicBrainz != null ? th.minMusicBrainz : DEFAULT_THRESHOLDS.minMusicBrainz;
    $('thYearEnd').value = th.maxYearEndRank;
    $('thAoty2010s').value = th.maxAoty2010sRank;
    $('thBb200').value = th.maxBillboard200Peak;
    $('thCmMin').value = th.minCmSalesMillions != null ? th.minCmSalesMillions : DEFAULT_THRESHOLDS.minCmSalesMillions;
    $('setShowRymScore').checked = Boolean(th.showRymScore);
    $('setShowCertifiedFallback').checked = Boolean(th.showCertifiedSalesFallback);
    $('setShowGrammyNoms').checked = th.showGrammyNominations !== false;
    $('setShowGmaNoms').checked = th.showGmaNominations !== false;
    $('setShowEastAsianAwardNoms').checked = th.showEastAsianAwardNominations !== false;
    $('setShowAlbumGenres').checked = s.showAlbumGenres !== false;
    $('setUseBuiltInUserEstimates').checked = s.useVerifiedUserScoreSnapshot !== false;
    $('setAutoHide').checked = s.autoHideWhenAppleMusicClosed !== false;
    $('setLaunchAtStartup').checked = Boolean(s.launchAtStartup);
    renderOverridesStatus();
    const verEl = $('appVersionInfo');
    if (verEl) {
      const info = appState.appInfo || {};
      const ver = info.version ? `v${info.version}` : 'v1.4.0';
      const build = info.buildTimestamp ? ` · 构建 ${info.buildTimestamp}` : '';
      const wv = info.webView2Version ? ` · WebView2 ${info.webView2Version}` : '';
      verEl.textContent = `Sleeve Note ${ver}${build}${wv}`;
    }
    renderUpdateStatus();
    openModal('settingsModal');
  }

  function renderUpdateStatus() {
    const row = $('updateStatusRow');
    const txt = $('updateStatusText');
    const dlBtn = $('btnDownloadUpdate');
    const checkBtn = $('btnCheckUpdate');
    const settingsBtn = $('btnSettings');
    const u = appState.updateInfo || {};
    const status = u.status || 'idle';
    const curVer = u.currentVersion || (appState.appInfo && appState.appInfo.version) || '1.4.1';
    const latestLabel = u.latestTag || (u.latestVersion ? `v${u.latestVersion}` : '');

    if (settingsBtn) {
      settingsBtn.classList.toggle('has-update', status === 'available');
      settingsBtn.title = status === 'available' && latestLabel
        ? `阈值与显示设置（发现新版本 ${latestLabel}）`
        : '阈值与显示设置';
    }

    if (checkBtn) {
      checkBtn.disabled = status === 'checking';
      checkBtn.textContent = status === 'checking' ? '检查中…' : '检查更新';
    }

    if (!row || !txt || !dlBtn) return;

    if (status === 'checking') {
      txt.textContent = '检查中…';
      txt.classList.remove('is-available');
      dlBtn.classList.add('hidden');
      row.classList.remove('hidden');
    } else if (status === 'available' && latestLabel) {
      txt.textContent = `发现新版本 ${latestLabel} ·`;
      txt.classList.add('is-available');
      dlBtn.classList.remove('hidden');
      row.classList.remove('hidden');
    } else if (status === 'latest') {
      txt.textContent = `当前已是最新 v${curVer}`;
      txt.classList.remove('is-available');
      dlBtn.classList.add('hidden');
      row.classList.remove('hidden');
    } else if (status === 'failed') {
      txt.textContent = '检查失败';
      txt.classList.remove('is-available');
      dlBtn.classList.add('hidden');
      row.classList.remove('hidden');
    } else {
      row.classList.add('hidden');
      dlBtn.classList.add('hidden');
    }
  }

  function renderOverridesStatus() {
    const ov = appState.overridesSummary;
    const builtInEl = $('builtInDataSummary');
    if (builtInEl) {
      const b = ov && ov.builtInSummary;
      if (b && (b.yearEndAlbums > 0 || b.rs500Count > 0)) {
        const parts = [];
        if (b.yearEndAlbums > 0) {
          parts.push(`${b.yearEndPublications} 大刊物 ${b.yearEndMinYear}–${b.yearEndMaxYear} 年终榜（${b.yearEndAlbums} 张 / ${b.yearEndEntries} 条）`);
        }
        if (b.aotyYearEndCount > 0) {
          const yrLabel = b.aotyYearEndMinYear === b.aotyYearEndMaxYear
            ? `${b.aotyYearEndMinYear}`
            : `${b.aotyYearEndMinYear}–${b.aotyYearEndMaxYear}`;
          parts.push(`AOTY 年终聚合（${yrLabel}，${b.aotyYearEndCount} 张）`);
        }
        if (b.userScoreTotalCount > 0) {
          parts.push(`RYM/AOTY 开源评分库（${b.userScoreTotalCount} 张）`);
        }
        if (b.rs500Count > 0) parts.push(`滚石 500 大（${b.rs500Count}）`);
        if (b.bb200Count > 0) parts.push(`BB200 走势（${b.bb200Count} 张）`);
        if (b.hot100RunsCount > 0) parts.push(`Hot 100 周榜（${b.hot100RunsCount} 曲）`);
        if (b.spotifyDailyCount > 0) parts.push(`Spotify 日榜（${b.spotifyDailyCount} 曲）`);
        if (b.melonCount > 0) parts.push(`Melon 榜单（${b.melonCount} 曲+实时/日榜）`);
        if (b.bbJapanRunsCount > 0 || b.bbJapanYearEndCount > 0) {
          parts.push(`Billboard Japan（${b.bbJapanRunsCount || 0} 周榜 / ${b.bbJapanYearEndCount || 0} 年终）`);
        }
        if (b.oriconAlbumsCount > 0 || b.oriconSinglesCount > 0) {
          parts.push(`Oricon 周冠（${b.oriconAlbumsCount || 0} 专 / ${b.oriconSinglesCount || 0} 曲）`);
        }
        if (b.bb200YearEndCount > 0 || b.hot100YearEndCount > 0) {
          parts.push(`BB200/Hot100 年终（${b.bb200YearEndCount || 0}/${b.hot100YearEndCount || 0}）`);
        }
        if (b.ifpiAlbumsCount > 0 || b.ifpiSinglesCount > 0) {
          parts.push(`IFPI 全球年榜（${b.ifpiAlbumsCount || 0}专/${b.ifpiSinglesCount || 0}曲）`);
        }
        if (b.riaaCount > 0) parts.push(`RIAA 认证（${b.riaaCount} 张+实时）`);
        if (b.cmSalesCount > 0) parts.push(`CM 全球销量（${b.cmSalesCount} 张）`);
        if (b.mtc2000sCount > 0) parts.push(`MTC 00s 十年榜（${b.mtc2000sCount}）`);
        if (b.aoty2010sCount > 0) parts.push(`AOTY 10s 十年榜（${b.aoty2010sCount}）`);
        if (b.decade2010sAlbums > 0) parts.push(`2010s 媒体十年榜（${b.decade2010sPubs || 15} 刊 / ${b.decade2010sAlbums} 张）`);
        if (b.grammyCount > 0) parts.push(`格莱美精选（${b.grammyCount}）`);
        if (b.gmaCount > 0) parts.push(`金曲奖（${b.gmaCount} 张）`);
        if (b.krAwardsAlbumCount > 0 || b.krAwardsSingleCount > 0) {
          parts.push(`韩国奖项（${b.krAwardsAlbumCount || 0} 专 / ${b.krAwardsSingleCount || 0} 曲）`);
        }
        if (b.jpAwardsAlbumCount > 0 || b.jpAwardsSingleCount > 0) {
          parts.push(`日本奖项（${b.jpAwardsAlbumCount || 0} 专 / ${b.jpAwardsSingleCount || 0} 曲）`);
        }
        builtInEl.textContent = `已内置权威数据：${parts.join(' · ')}`;
        builtInEl.classList.remove('hidden');
      } else {
        builtInEl.classList.add('hidden');
      }
    }

    const el = $('importStatus');
    const clearBtn = $('btnClearOverrides');
    const syncDot = $('syncDot');
    const syncText = $('syncStatusText');
    if (syncDot && syncText) {
      const ss = appState.syncServer;
      if (ss && ss.isRunning && ss.port) {
        syncDot.classList.add('online');
        syncText.textContent = `同步服务运行中 · 127.0.0.1:${ss.port}`;
      } else {
        syncDot.classList.remove('online');
        syncText.textContent = '本地同步服务未启动';
      }
    }
    if (!el) return;

    let hasOverrides = false;
    if (ov) {
      hasOverrides = (ov.customUserScoresCount > 0)
        || (ov.customCmSalesCount > 0)
        || (ov.decade2010sCount > 0)
        || (Array.isArray(ov.yearEndYears) && ov.yearEndYears.length > 0);
    }
    if (clearBtn) {
      clearBtn.classList.toggle('hidden', !hasOverrides);
    }

    if (appState.lastImportPreview) {
      el.textContent = appState.lastImportPreview;
      el.title = appState.lastImportPreview;
      return;
    }
    if (!ov) {
      el.textContent = '尚未手动导入自定义榜单';
      return;
    }
    const parts = [];
    if (ov.customUserScoresCount > 0) parts.push(`用户分(${ov.customUserScoresCount}张)`);
    if (ov.customCmSalesCount > 0) parts.push(`CM销量(${ov.customCmSalesCount}张)`);
    if (ov.decade2010sCount > 0) parts.push(`10s(${ov.decade2010sCount}张)`);
    if (Array.isArray(ov.yearEndYears) && ov.yearEndYears.length > 0) {
      parts.push(ov.yearEndYears.slice(0, 3).map(x => `${x.year}(${x.count})`).join(' '));
    }
    el.textContent = parts.length > 0 ? `已校准：${parts.join(' · ')}` : '尚未手动导入自定义榜单';
    el.title = el.textContent;
  }

  function openRematchModal() {
    const model = getActiveModel();
    const np = model.nowPlaying || {};
    const c = model.critics || {};
    $('rematchInput').value = np.album ? `${np.album} ${np.artist}` : '';
    $('edPrimaryGenre').value = c.primaryGenre ?? '';
    $('edSubgenres').value = Array.isArray(c.subgenres) ? c.subgenres.join(', ') : '';
    $('edMtc').value = c.metacriticScore ?? '';
    $('edRs500').value = c.rs500Rank ?? '';
    $('edP4k').value = c.pitchforkScore ?? '';
    $('edRs').value = c.rollingStoneScore ?? '';
    $('edSlant').value = c.slantScore ?? '';
    $('edRym').value = c.rymScore ?? '';
    $('edAoty').value = c.aotyUserScore ?? '';
    $('edMb').value = c.musicBrainzScore ?? '';
    $('edAotyYe').value = c.aotyYearEndRank ?? '';
    $('edAoty2010s').value = c.aoty2010sRank ?? '';
    $('edMtcYe').value = c.mtcYearEndRank ?? '';
    $('edBb200').value = c.billboard200Peak ?? '';
    $('edBb200PeakWeek').value = c.bb200PeakWeekUnits ? (c.bb200PeakWeekUnits / 10000).toFixed(1) : '';
    $('edCmEas').value = c.cmCspcTotal ? (c.cmCspcTotal / 1000000).toFixed(2) : '';
    $('edCmPure').value = c.cmPureSales ? (c.cmPureSales / 1000000).toFixed(2) : '';
    $('edGrammyWins').value = c.grammyWins ?? '';
    $('edGrammyNoms').value = c.grammyNominations ?? '';
    $('edGmaCeremony').value = c.gmaCeremony ?? '';
    $('edGmaWins').value = c.gmaWins ?? '';
    $('edGmaNoms').value = c.gmaNominations ?? '';
    $('edP4kBnm').checked = Boolean(c.pitchforkBnm);
    $('edGrammyAoty').checked = Boolean(c.grammyAotyWin);
    $('edGmaAoty').checked = Boolean(c.gmaAlbumOfYearWin);
    $('edGmaMandarin').checked = Boolean(c.gmaMandarinAlbumWin);
    openModal('rematchModal');
  }

  function setSegActive(containerId, val) {
    const c = $(containerId);
    c.querySelectorAll('.seg-btn').forEach(btn => {
      btn.classList.toggle('active', btn.dataset.val === val);
    });
  }

  function getSegActive(containerId) {
    const active = $(containerId).querySelector('.seg-btn.active');
    return active ? active.dataset.val : null;
  }

  // Event wiring
  function bindEvents() {
    // Drag window from topbar (6px movement threshold prevents accidental click-to-float)
    $('dragHandle').addEventListener('mousedown', (e) => {
      if (e.button !== 0 || e.target.closest('button')) return;
      const sx = e.screenX, sy = e.screenY;
      let started = false;
      const onMove = (mv) => {
        if (!started && Math.hypot(mv.screenX - sx, mv.screenY - sy) >= 6) {
          started = true;
          cleanup();
          postHost('startDrag');
        }
      };
      const cleanup = () => {
        window.removeEventListener('mousemove', onMove);
        window.removeEventListener('mouseup', cleanup);
      };
      window.addEventListener('mousemove', onMove);
      window.addEventListener('mouseup', cleanup);
    });

    $('btnSnapDock').addEventListener('click', () => postHost('snapDock', { side: 'right' }));
    $('btnPinOpen').addEventListener('click', () => postHost('pinOpen'));

    let lastHoldActive = false;
    const syncInteractionHold = () => {
      const modalOpen = ['archiveModal', 'settingsModal', 'rematchModal'].some(
        (id) => {
          const el = $(id);
          return el && !el.classList.contains('hidden') && !el.classList.contains('is-closing');
        }
      );
      const ae = document.activeElement;
      const inputFocused = Boolean(ae && (ae.tagName === 'INPUT' || ae.tagName === 'TEXTAREA' || ae.tagName === 'SELECT'));
      const active = modalOpen || inputFocused;
      if (active !== lastHoldActive) {
        lastHoldActive = active;
        postHost('setInteractionHold', { active });
      }
    };
    document.addEventListener('focusin', syncInteractionHold);
    document.addEventListener('focusout', () => setTimeout(syncInteractionHold, 60));

    const handleCollapseToggle = () => {
      if (activeCollapseSeq !== null) {
        cancelPanelCollapseExit(true);
        return;
      }
      if (appState.dock && appState.dock.isCollapsed) {
        armPanelPreEnter();
      }
      postHost('toggleCollapse');
    };
    $('btnCollapse').addEventListener('click', handleCollapseToggle);
    $('collapsedStrip').addEventListener('click', handleCollapseToggle);
    $('btnEdgeTuck').addEventListener('click', handleCollapseToggle);
    $('btnHide').addEventListener('click', () => postHost('hideWindow'));

    // Frosted sticky topbar hairline when content is scrolled
    $('mainContent').addEventListener('scroll', () => {
      const tb = $('topbar');
      if (tb) tb.classList.toggle('scrolled', $('mainContent').scrollTop > 6);
    }, { passive: true });

    const copyText = (text) => {
      if (!text) return;
      if (window.chrome && window.chrome.webview) {
        postHost('copyText', { text });
      } else if (navigator.clipboard && navigator.clipboard.writeText) {
        navigator.clipboard.writeText(text).then(() => showToast(`已复制：${text}`)).catch(() => {});
      }
    };

    $('trackTitle').addEventListener('click', () => {
      const np = getActiveModel().nowPlaying;
      if (np && np.title) copyText(np.artist ? `${np.artist} - ${np.title}` : np.title);
    });
    $('trackAlbum').addEventListener('click', () => {
      const np = getActiveModel().nowPlaying;
      if (np && np.album) copyText(np.artist ? `${np.artist} - ${np.album}` : np.album);
    });

    // Click backdrop to close modals
    ['archiveModal', 'settingsModal', 'rematchModal'].forEach((id) => {
      $(id).addEventListener('click', (e) => {
        if (e.target === $(id)) {
          closeModal(id, syncInteractionHold);
          syncInteractionHold();
        }
      });
    });

    // Keyboard shortcuts: Esc closes modal / cancels inline score; Ctrl+F focuses archive search
    document.addEventListener('keydown', (e) => {
      if (e.key === 'Escape') {
        const inlineEl = $('myScoreInline');
        if (inlineEl && !inlineEl.classList.contains('hidden')) {
          inlineEl.classList.add('hidden');
          $('myScoreNum').classList.remove('hidden');
          syncInteractionHold();
          return;
        }
        ['archiveModal', 'settingsModal', 'rematchModal'].forEach((id) => {
          closeModal(id, syncInteractionHold);
        });
        syncInteractionHold();
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'f') {
        if (!$('archiveModal').classList.contains('hidden')) {
          e.preventDefault();
          $('archiveSearchInput').focus();
          $('archiveSearchInput').select();
        }
      }
    });

    $('btnPrevTrack').addEventListener('click', (e) => {
      e.stopPropagation();
      if (!demoMode) postHost('mediaControl', { action: 'prev' });
    });
    $('btnPlayPause').addEventListener('click', (e) => {
      e.stopPropagation();
      if (!demoMode) postHost('mediaControl', { action: 'playPause' });
    });
    $('btnNextTrack').addEventListener('click', (e) => {
      e.stopPropagation();
      if (!demoMode) postHost('mediaControl', { action: 'next' });
    });

    $('btnClipGrab').addEventListener('click', () => {
      if (demoMode) {
        showToast('请在播放真实专辑时使用剪贴板识分');
        return;
      }
      postHost('parseClipboardUserScores');
    });

    $('btnRefresh').addEventListener('click', () => {
      if (demoMode) {
        showToast('预览模式下无需刷新');
        return;
      }
      postHost('refreshCritics');
    });

    $('btnWikiLink').addEventListener('click', (e) => {
      if (e.target.dataset.url) postHost('openUrl', { url: e.target.dataset.url });
    });
    $('btnMbLink').addEventListener('click', (e) => {
      if (e.target.dataset.url) postHost('openUrl', { url: e.target.dataset.url });
    });
    $('btnRymLink').addEventListener('click', (e) => {
      if (e.target.dataset.url) postHost('openUrl', { url: e.target.dataset.url });
    });
    $('btnAotyLink').addEventListener('click', (e) => {
      if (e.target.dataset.url) postHost('openUrl', { url: e.target.dataset.url });
    });
    if ($('btnCmLink')) {
      $('btnCmLink').addEventListener('click', (e) => {
        if (e.target.dataset.url) postHost('openUrl', { url: e.target.dataset.url });
      });
    }
    if ($('btnRiaaLink')) {
      $('btnRiaaLink').addEventListener('click', (e) => {
        if (e.target.dataset.url) postHost('openUrl', { url: e.target.dataset.url });
      });
    }
    if ($('btnKworbLink')) {
      $('btnKworbLink').addEventListener('click', (e) => {
        if (e.target.dataset.url) postHost('openUrl', { url: e.target.dataset.url });
      });
    }
    if ($('btnSpoDailyLink')) {
      $('btnSpoDailyLink').addEventListener('click', (e) => {
        if (e.target.dataset.url) postHost('openUrl', { url: e.target.dataset.url });
      });
    }
    if ($('btnUkChartLink')) {
      $('btnUkChartLink').addEventListener('click', (e) => {
        if (e.target.dataset.url) postHost('openUrl', { url: e.target.dataset.url });
      });
    }
    if ($('btnHddLink')) {
      $('btnHddLink').addEventListener('click', (e) => {
        if (e.target.dataset.url) postHost('openUrl', { url: e.target.dataset.url });
      });
    }
    if ($('btnMelonLink')) {
      $('btnMelonLink').addEventListener('click', (e) => {
        if (e.target.dataset.url) postHost('openUrl', { url: e.target.dataset.url });
      });
    }

    const commGridEl = $('commercialGrid');
    if (commGridEl) {
      commGridEl.addEventListener('click', (e) => {
        const bbTarget = e.target.closest('[data-action="toggle-bb200"]');
        if (bbTarget) {
          bb200ChartExpanded = !bb200ChartExpanded;
          render();
          return;
        }
        const yeTarget = e.target.closest('[data-action^="toggle-yechart:"]');
        if (yeTarget) {
          const kind = yeTarget.dataset.action.split(':')[1] || null;
          activeYearEndChart = (activeYearEndChart === kind) ? null : kind;
          render();
          return;
        }
        const certTarget = e.target.closest('[data-action="toggle-cert"]');
        if (certTarget) {
          certBreakdownExpanded = !certBreakdownExpanded;
          render();
        }
      });
    }
    const singleGridEl = $('singleGrid');
    if (singleGridEl) {
      singleGridEl.addEventListener('click', (e) => {
        const trTarget = e.target.closest('[data-action^="toggle-singlechart:"]');
        if (trTarget) {
          const kind = trTarget.dataset.action.split(':')[1] || null;
          activeSingleChart = (activeSingleChart === kind) ? null : kind;
          render();
          return;
        }
        const yeTarget = e.target.closest('[data-action^="toggle-singleye:"]');
        if (yeTarget) {
          const kind = yeTarget.dataset.action.split(':')[1] || null;
          activeSingleYearEndChart = (activeSingleYearEndChart === kind) ? null : kind;
          render();
        }
      });
    }
    const commEditBtn = $('btnOpenCommercialEdit');
    if (commEditBtn) {
      commEditBtn.addEventListener('click', () => {
        openRematchModal();
        syncInteractionHold();
      });
    }
    const grammyEditBtn = $('btnOpenGrammyEdit');
    if (grammyEditBtn) {
      grammyEditBtn.addEventListener('click', () => {
        openRematchModal();
        syncInteractionHold();
      });
    }
    const grammyPanelEl = $('grammyPanel');
    if (grammyPanelEl) {
      grammyPanelEl.addEventListener('click', (e) => {
        const tg = e.target.closest('[data-action="toggle-grammy"]');
        if (!tg) return;
        grammyExpanded = !grammyExpanded;
        render();
      });
    }
    const gmaPanelEl = $('gmaPanel');
    if (gmaPanelEl) {
      gmaPanelEl.addEventListener('click', (e) => {
        const tg = e.target.closest('[data-action="toggle-gma"]');
        if (!tg) return;
        gmaExpanded = !gmaExpanded;
        render();
      });
    }
    const krAwardsPanelEl = $('krAwardsPanel');
    if (krAwardsPanelEl) {
      krAwardsPanelEl.addEventListener('click', (e) => {
        const tg = e.target.closest('[data-action="toggle-kr-awards"]');
        if (!tg) return;
        krAwardsExpanded = !krAwardsExpanded;
        render();
      });
    }
    const jpAwardsPanelEl = $('jpAwardsPanel');
    if (jpAwardsPanelEl) {
      jpAwardsPanelEl.addEventListener('click', (e) => {
        const tg = e.target.closest('[data-action="toggle-jp-awards"]');
        if (!tg) return;
        jpAwardsExpanded = !jpAwardsExpanded;
        render();
      });
    }

    $('yearEndSummary').addEventListener('click', () => {
      if ($('yearEndSummary').dataset.canExpand !== '1') return;
      yearEndExpanded = !yearEndExpanded;
      render();
    });
    if ($('decadeListsSummary')) {
      $('decadeListsSummary').addEventListener('click', () => {
        if ($('decadeListsSummary').dataset.canExpand !== '1') return;
        decadeListsExpanded = !decadeListsExpanded;
        render();
      });
    }

    $('btnToggleHidden').addEventListener('click', () => {
      showHiddenCritics = !showHiddenCritics;
      render();
    });

    // Demo controls
    $('btnDemoPreview').addEventListener('click', () => {
      demoMode = true;
      render();
    });
    $('btnSwitchDemo').addEventListener('click', () => {
      demoIndex = (demoIndex + 1) % DEMO_ALBUMS.length;
      yearEndExpanded = false;
      decadeListsExpanded = false;
      bb200ChartExpanded = false;
      activeYearEndChart = null;
      activeSingleChart = null;
      activeSingleYearEndChart = null;
      certBreakdownExpanded = false;
      grammyExpanded = false;
      gmaExpanded = false;
      krAwardsExpanded = false;
      jpAwardsExpanded = false;
      render();
    });
    $('btnExitDemo').addEventListener('click', () => {
      demoMode = false;
      render();
    });

    // Rating target segmented control
    $('ratingTargetSwitch').addEventListener('click', (e) => {
      const btn = e.target.closest('.seg-btn');
      if (!btn) return;
      ratingTarget = btn.dataset.target;
      $('ratingTargetSwitch').querySelectorAll('.seg-btn').forEach(b => b.classList.toggle('active', b === btn));
      renderMyRating(getActiveModel());
    });

    // Slider live preview + commit
    const slider = $('myScoreSlider');
    slider.addEventListener('input', () => {
      $('myScoreNum').textContent = Number(slider.value).toFixed(1);
      updateSliderTrack(slider.value);
    });
    slider.addEventListener('change', () => {
      commitRating(parseFloat(slider.value), $('myNoteInput').value);
    });

    // Inline 0.1-precision score typing when clicking the big score number
    const scoreInline = $('myScoreInline');
    $('myScoreNum').addEventListener('click', () => {
      const model = getActiveModel();
      const entry = ratingTarget === 'album' ? model.albumRating : model.trackRating;
      scoreInline.value = entry && entry.score != null ? Number(entry.score).toFixed(1) : '';
      $('myScoreNum').classList.add('hidden');
      scoreInline.classList.remove('hidden');
      scoreInline.focus();
      scoreInline.select();
    });

    const finishInlineScore = () => {
      if (scoreInline.classList.contains('hidden')) return;
      const raw = scoreInline.value.trim();
      scoreInline.classList.add('hidden');
      $('myScoreNum').classList.remove('hidden');
      if (raw !== '') {
        const parsed = parseFloat(raw);
        if (!Number.isNaN(parsed)) {
          const clamped = Math.max(0, Math.min(10, Math.round(parsed * 10) / 10));
          commitRating(clamped, $('myNoteInput').value);
        }
      }
    };
    scoreInline.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') { e.preventDefault(); finishInlineScore(); }
      else if (e.key === 'Escape') { scoreInline.classList.add('hidden'); $('myScoreNum').classList.remove('hidden'); }
    });
    scoreInline.addEventListener('blur', finishInlineScore);

    $('btnScoreMinus').addEventListener('click', (e) => {
      const step = e.shiftKey ? 0.1 : 0.5;
      const model = getActiveModel();
      const entry = ratingTarget === 'album' ? model.albumRating : model.trackRating;
      const cur = entry && entry.score != null ? entry.score : 8.0;
      const next = Math.max(0, Math.round((cur - step) * 10) / 10);
      commitRating(next, $('myNoteInput').value);
    });

    $('btnScorePlus').addEventListener('click', (e) => {
      const step = e.shiftKey ? 0.1 : 0.5;
      const model = getActiveModel();
      const entry = ratingTarget === 'album' ? model.albumRating : model.trackRating;
      const cur = entry && entry.score != null ? entry.score : 7.5;
      const next = Math.min(10, Math.round((cur + step) * 10) / 10);
      commitRating(next, $('myNoteInput').value);
    });

    $('btnScoreClear').addEventListener('click', () => {
      commitRating(null, $('myNoteInput').value);
    });

    const noteInput = $('myNoteInput');
    const saveNote = () => {
      const model = getActiveModel();
      const entry = ratingTarget === 'album' ? model.albumRating : model.trackRating;
      const currentScore = entry ? entry.score : null;
      const prevNote = (entry && entry.note) || '';
      if (noteInput.value.trim() !== prevNote.trim()) {
        commitRating(currentScore, noteInput.value);
      }
    };
    noteInput.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') {
        e.preventDefault();
        saveNote();
        noteInput.blur();
      }
    });
    noteInput.addEventListener('blur', saveNote);

    // Archive modal
    const openArchive = () => {
      openModal('archiveModal');
      syncInteractionHold();
      postHost('getArchive');
    };
    $('btnArchive').addEventListener('click', openArchive);
    $('btnEmptyArchive').addEventListener('click', openArchive);
    $('btnCloseArchive').addEventListener('click', () => {
      closeModal('archiveModal', syncInteractionHold);
      syncInteractionHold();
    });
    $('archiveTabs').addEventListener('click', (e) => {
      const btn = e.target.closest('.seg-btn');
      if (!btn) return;
      archiveTab = btn.dataset.tab;
      $('archiveTabs').querySelectorAll('.seg-btn').forEach(b => b.classList.toggle('active', b === btn));
      renderArchive();
    });
    $('archiveSearchInput').addEventListener('input', (e) => {
      archiveQuery = e.target.value;
      renderArchive();
    });
    if ($('btnHotBackupDb')) {
      $('btnHotBackupDb').addEventListener('click', () => postHost('hotBackupDatabase'));
    }
    if ($('btnHotBackupDbSettings')) {
      $('btnHotBackupDbSettings').addEventListener('click', () => postHost('hotBackupDatabase'));
    }
    if ($('btnRestoreDbSettings')) {
      $('btnRestoreDbSettings').addEventListener('click', () => postHost('restoreDatabase'));
    }
    if ($('btnOpenLogs')) {
      $('btnOpenLogs').addEventListener('click', () => postHost('openLogsFolder'));
    }
    if ($('btnCopyDiagnostics')) {
      $('btnCopyDiagnostics').addEventListener('click', () => postHost('copyDiagnostics'));
    }
    if ($('btnCheckUpdate')) {
      $('btnCheckUpdate').addEventListener('click', () => postHost('checkForUpdates'));
    }
    if ($('btnDownloadUpdate')) {
      $('btnDownloadUpdate').addEventListener('click', () => postHost('openUpdateRelease'));
    }
    $('btnExportJson').addEventListener('click', () => postHost('exportArchive', { format: 'json' }));
    $('btnExportCsv').addEventListener('click', () => postHost('exportArchive', { format: 'csv' }));

    // Settings modal
    $('btnSettings').addEventListener('click', () => {
      openSettingsModal();
      syncInteractionHold();
    });
    $('btnCloseSettings').addEventListener('click', () => {
      closeModal('settingsModal', syncInteractionHold);
      syncInteractionHold();
    });
    ['setDockSide', 'setTheme'].forEach(id => {
      $(id).addEventListener('click', (e) => {
        const btn = e.target.closest('.seg-btn');
        if (!btn) return;
        setSegActive(id, btn.dataset.val);
      });
    });
    const secOrderList = $('sectionOrderList');
    if (secOrderList) {
      secOrderList.addEventListener('click', (e) => {
        const btn = e.target.closest('.order-move-btn');
        if (!btn || btn.disabled) return;
        const idx = parseInt(btn.dataset.moveIdx, 10);
        const dir = parseInt(btn.dataset.moveDir, 10);
        const target = idx + dir;
        if (Number.isNaN(idx) || Number.isNaN(dir) || target < 0 || target >= editingSectionOrder.length) return;
        const tmp = editingSectionOrder[idx];
        editingSectionOrder[idx] = editingSectionOrder[target];
        editingSectionOrder[target] = tmp;
        renderSectionOrderEditor();
      });
    }
    if ($('btnFallbackClipGrab')) {
      $('btnFallbackClipGrab').addEventListener('click', () => $('btnClipGrab').click());
    }
    if ($('btnFallbackRematch')) {
      $('btnFallbackRematch').addEventListener('click', () => $('btnOpenRematch').click());
    }
    if ($('btnFallbackToggleHidden')) {
      $('btnFallbackToggleHidden').addEventListener('click', () => $('btnToggleHidden').click());
    }
    $('btnResetThresholds').addEventListener('click', () => {
      editingSectionOrder = [...DEFAULT_SECTION_ORDER];
      renderSectionOrderEditor();
      if ($('setPrioritizePopCommercial')) $('setPrioritizePopCommercial').checked = true;
      $('thMtc').value = DEFAULT_THRESHOLDS.minMetacritic;
      $('thP4k').value = DEFAULT_THRESHOLDS.minPitchfork;
      $('thRs').value = DEFAULT_THRESHOLDS.minRollingStone;
      $('thSlant').value = DEFAULT_THRESHOLDS.minSlant;
      $('thRym').value = DEFAULT_THRESHOLDS.minRym;
      $('thAoty').value = DEFAULT_THRESHOLDS.minAotyUser;
      $('thMb').value = DEFAULT_THRESHOLDS.minMusicBrainz;
      $('thYearEnd').value = DEFAULT_THRESHOLDS.maxYearEndRank;
      $('thAoty2010s').value = DEFAULT_THRESHOLDS.maxAoty2010sRank;
      $('thBb200').value = DEFAULT_THRESHOLDS.maxBillboard200Peak;
      $('thCmMin').value = DEFAULT_THRESHOLDS.minCmSalesMillions;
      $('setShowRymScore').checked = DEFAULT_THRESHOLDS.showRymScore;
      $('setShowCertifiedFallback').checked = DEFAULT_THRESHOLDS.showCertifiedSalesFallback;
      $('setShowGrammyNoms').checked = DEFAULT_THRESHOLDS.showGrammyNominations;
      $('setShowGmaNoms').checked = DEFAULT_THRESHOLDS.showGmaNominations;
      $('setShowEastAsianAwardNoms').checked = DEFAULT_THRESHOLDS.showEastAsianAwardNominations;
    });
    $('btnOpenAotyList').addEventListener('click', () => {
      const val = $('importTargetSelect').value;
      let url;
      if (val === 'cm_sales') {
        url = 'https://chartmasters.org/top-album/';
      } else if (val === 'rym_chart') {
        url = 'https://rateyourmusic.com/charts/top/album/all-time/';
      } else if (val === 'aoty_users') {
        url = 'https://www.albumoftheyear.org/ratings/user-highest-rated/all/';
      } else if (val === '2010s') {
        url = 'https://www.albumoftheyear.org/list/summary/2010s/';
      } else {
        url = `https://www.albumoftheyear.org/list/summary/${val}/`;
      }
      postHost('openUrl', { url });
    });
    $('btnImportAotyClipboard').addEventListener('click', () => {
      const val = $('importTargetSelect').value;
      const isSpecial = val === 'cm_sales' || val === 'rym_chart' || val === 'aoty_users' || val === '2010s';
      postHost('importAotyClipboard', {
        targetKind: isSpecial ? val : 'yearend',
        year: isSpecial ? null : parseInt(val, 10)
      });
    });
    $('btnImportAoty').addEventListener('click', () => {
      const rawText = $('importAotyText').value.trim();
      if (!rawText) {
        showToast('请先粘贴从官网页面复制的内容或 CSV');
        return;
      }
      const val = $('importTargetSelect').value;
      const isSpecial = val === 'cm_sales' || val === 'rym_chart' || val === 'aoty_users' || val === '2010s';
      postHost('importAotyList', {
        targetKind: isSpecial ? val : 'yearend',
        year: isSpecial ? null : parseInt(val, 10),
        rawText
      });
    });
    $('btnImportAotyFile').addEventListener('click', () => {
      const val = $('importTargetSelect').value;
      const isSpecial = val === 'cm_sales' || val === 'rym_chart' || val === 'aoty_users' || val === '2010s';
      postHost('importAotyFile', {
        targetKind: isSpecial ? val : 'yearend',
        year: isSpecial ? null : parseInt(val, 10)
      });
    });
    $('btnClearOverrides').addEventListener('click', () => {
      postHost('clearAotyOverrides', { scope: 'all' });
    });
    $('btnCopySyncScript').addEventListener('click', () => {
      postHost('copySyncUserscript');
    });
    $('btnOpenSyncScript').addEventListener('click', () => {
      postHost('openSyncUserscriptFolder');
    });
    $('btnSaveSettings').addEventListener('click', () => {
      const updated = {
        ...appState.settings,
        dockSide: getSegActive('setDockSide') || 'right',
        theme: getSegActive('setTheme') || 'dark',
        autoHideWhenAppleMusicClosed: $('setAutoHide').checked,
        launchAtStartup: $('setLaunchAtStartup').checked,
        showAlbumGenres: $('setShowAlbumGenres').checked,
        useVerifiedUserScoreSnapshot: $('setUseBuiltInUserEstimates').checked,
        sectionOrder: [...editingSectionOrder],
        prioritizeCommercialForMainstreamPop: $('setPrioritizePopCommercial') ? $('setPrioritizePopCommercial').checked : true,
        thresholds: {
          minMetacritic: parseInt($('thMtc').value, 10) || 0,
          minPitchfork: parseFloat($('thP4k').value) || 0,
          minRollingStone: parseFloat($('thRs').value) || 0,
          minSlant: parseFloat($('thSlant').value) || 0,
          minRym: parseFloat($('thRym').value) || 0,
          minAotyUser: parseInt($('thAoty').value, 10) || 0,
          minMusicBrainz: parseFloat($('thMb').value) || 0,
          maxYearEndRank: parseInt($('thYearEnd').value, 10) || 50,
          maxAoty2010sRank: parseInt($('thAoty2010s').value, 10) || 100,
          maxBillboard200Peak: parseInt($('thBb200').value, 10) || 20,
          minCmSalesMillions: parseFloat($('thCmMin').value) || 0,
          showRymScore: $('setShowRymScore').checked,
          showCertifiedSalesFallback: $('setShowCertifiedFallback').checked,
          showGrammyNominations: $('setShowGrammyNoms').checked,
          showGmaNominations: $('setShowGmaNoms').checked,
          showEastAsianAwardNominations: $('setShowEastAsianAwardNoms').checked
        }
      };
      appState.settings = updated;
      postHost('saveSettings', { settings: updated });
      closeModal('settingsModal', syncInteractionHold);
      syncInteractionHold();
      render();
    });

    // Rematch modal
    $('btnOpenRematch').addEventListener('click', () => {
      openRematchModal();
      syncInteractionHold();
    });
    $('btnCloseRematch').addEventListener('click', () => {
      closeModal('rematchModal', syncInteractionHold);
      syncInteractionHold();
    });
    $('btnDoRematch').addEventListener('click', () => {
      const q = $('rematchInput').value.trim();
      if (!q) return;
      postHost('manualRematch', { query: q });
      closeModal('rematchModal', syncInteractionHold);
      syncInteractionHold();
      showToast('正在重新检索专辑乐评…');
    });
    $('btnForceRefresh').addEventListener('click', () => {
      postHost('refreshCritics');
      closeModal('rematchModal', syncInteractionHold);
      syncInteractionHold();
      showToast('正在重新拉取最新数据…');
    });
    $('btnSaveManualCritics').addEventListener('click', () => {
      const numOrNull = (id, isFloat) => {
        const v = $(id).value.trim();
        if (!v) return null;
        const n = isFloat ? parseFloat(v) : parseInt(v, 10);
        return Number.isNaN(n) ? null : n;
      };
      postHost('manualEditCritics', {
        payload: {
          primaryGenre: $('edPrimaryGenre').value.trim(),
          subgenres: $('edSubgenres').value.trim(),
          metacriticScore: numOrNull('edMtc', false),
          rs500Rank: numOrNull('edRs500', false),
          pitchforkScore: numOrNull('edP4k', true),
          pitchforkBnm: $('edP4kBnm').checked,
          rollingStoneScore: numOrNull('edRs', true),
          slantScore: numOrNull('edSlant', true),
          rymScore: numOrNull('edRym', true),
          aotyUserScore: numOrNull('edAoty', false),
          musicBrainzScore: numOrNull('edMb', true),
          aotyYearEndRank: numOrNull('edAotyYe', false),
          aoty2010sRank: numOrNull('edAoty2010s', false),
          mtcYearEndRank: numOrNull('edMtcYe', false),
          billboard200Peak: numOrNull('edBb200', false),
          bb200PeakWeekWan: numOrNull('edBb200PeakWeek', true),
          cmCspcMillions: numOrNull('edCmEas', true),
          cmPureSalesMillions: numOrNull('edCmPure', true),
          grammyWins: numOrNull('edGrammyWins', false),
          grammyNominations: numOrNull('edGrammyNoms', false),
          grammyAotyWin: $('edGrammyAoty').checked,
          gmaCeremony: numOrNull('edGmaCeremony', false),
          gmaWins: numOrNull('edGmaWins', false),
          gmaNominations: numOrNull('edGmaNoms', false),
          gmaAlbumOfYearWin: $('edGmaAoty').checked,
          gmaMandarinAlbumWin: $('edGmaMandarin').checked
        }
      });
      closeModal('rematchModal', syncInteractionHold);
      syncInteractionHold();
    });
  }

  // Receive host messages
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', (event) => {
      const msg = event.data;
      if (!msg || !msg.type) return;

      if (msg.type === 'prepareExpand') {
        armPanelPreEnter();
        return;
      }
      if (msg.type === 'prepareCollapse') {
        if (msg.payload && typeof msg.payload.seq === 'number') {
          startPanelCollapseExit(msg.payload.seq);
        }
        return;
      }
      if (msg.type === 'cancelCollapse') {
        cancelPanelCollapseExit(false);
        return;
      }

      if (msg.type === 'state') {
        const prevAlbumKey = appState.nowPlaying && appState.nowPlaying.albumKey;
        const prevTrackKey = appState.nowPlaying && appState.nowPlaying.trackKey;
        const prevCollapsed = wasCollapsedState;
        appState = { ...appState, ...msg.payload };
        const nextNp = appState.nowPlaying || {};
        const nextConnected = Boolean(nextNp.isConnected);
        const nextAlbumKey = nextConnected ? (nextNp.albumKey || '') : '';
        const nextTrackKey = nextConnected ? (nextNp.trackKey || '') : '';
        const nextCollapsed = Boolean(appState.dock && appState.dock.isCollapsed);
        wasCollapsedState = nextCollapsed;

        const justExpanded = prevCollapsed && !nextCollapsed;
        if (justExpanded) {
          armPanelPreEnter();
        }

        const didAlbumSwap = Boolean(nextAlbumKey && lastAnimatedAlbumKey && nextAlbumKey !== lastAnimatedAlbumKey);
        const didTrackSwap = Boolean(!didAlbumSwap && nextTrackKey && lastAnimatedTrackKey && nextTrackKey !== lastAnimatedTrackKey);

        if (nextAlbumKey && nextAlbumKey !== prevAlbumKey) {
          showHiddenCritics = false;
          yearEndExpanded = false;
          decadeListsExpanded = false;
          bb200ChartExpanded = false;
          activeYearEndChart = null;
          activeSingleChart = null;
          activeSingleYearEndChart = null;
          certBreakdownExpanded = false;
          grammyExpanded = false;
          gmaExpanded = false;
          krAwardsExpanded = false;
          jpAwardsExpanded = false;
        } else if (nextTrackKey && nextTrackKey !== prevTrackKey) {
          activeSingleChart = null;
          activeSingleYearEndChart = null;
        }
        if (nextConnected) {
          demoMode = false;
        }
        render();
        renderOverridesStatus();
        renderUpdateStatus();

        if (justExpanded) {
          playPanelEnter();
        } else if (!prevCollapsed && nextCollapsed) {
          clearTimeout(collapseExitTimer);
          activeCollapseSeq = null;
          const panel = $('mainPanel');
          if (panel) panel.classList.remove('is-collapsing', 'panel-pre-enter', 'panel-enter-active');
          playEdgePillEnter();
        }

        if (!nextConnected) {
          lastAnimatedAlbumKey = '';
          lastAnimatedTrackKey = '';
        } else {
          if (!nextCollapsed && !justExpanded) {
            if (didAlbumSwap) {
              triggerSectionsSwap([$('criticsCard'), $('commercialCard'), $('grammyCard'), $('gmaCard'), $('krAwardsCard'), $('jpAwardsCard'), $('singleCard')]);
            } else if (didTrackSwap) {
              triggerSectionsSwap([$('singleCard')]);
            }
          }
          if (nextAlbumKey) lastAnimatedAlbumKey = nextAlbumKey;
          if (nextTrackKey) lastAnimatedTrackKey = nextTrackKey;
        }
      } else if (msg.type === 'statsTick') {
        if (!demoMode && msg.payload && msg.payload.stats) {
          appState.stats = msg.payload.stats;
          renderStats(appState.stats, appState.nowPlaying && appState.nowPlaying.albumTrackCount);
          if (typeof msg.payload.durationSeconds === 'number') {
            updateProgressBar(msg.payload.positionSeconds || 0, msg.payload.durationSeconds || 0);
          }
        }
      } else if (msg.type === 'archive') {
        archiveData = msg.payload;
        renderArchive();
      } else if (msg.type === 'importResult') {
        if (msg.payload && msg.payload.success) {
          const box = $('importAotyText');
          if (box) box.value = '';
        }
      } else if (msg.type === 'toast') {
        if (msg.payload && msg.payload.message) {
          showToast(msg.payload.message);
        }
      }
    });
  }

  bindEvents();
  if (!(window.chrome && window.chrome.webview) && window.location.search) {
    try {
      const qs = new URLSearchParams(window.location.search);
      const t = qs.get('theme');
      if (t === 'light' || t === 'dark' || t === 'immersive') appState.settings.theme = t;
      const d = qs.get('demo');
      if (d === '0' || d === '1' || d === '2' || d === '3') {
        demoMode = true;
        demoIndex = parseInt(d, 10);
      }
      if (qs.get('bb200') === '1') {
        bb200ChartExpanded = true;
      }
      const yeChartParam = qs.get('yechart');
      if (yeChartParam === 'bb200ye' || yeChartParam === 'ifpiAlbum' || yeChartParam === 'hot100ye' || yeChartParam === 'ifpiSingle') {
        activeYearEndChart = yeChartParam;
      }
      if (qs.get('cert') === '1') {
        certBreakdownExpanded = true;
      }
      if (qs.get('grammy') === '1') {
        grammyExpanded = true;
      }
      if (qs.get('decade') === '1') {
        decadeListsExpanded = true;
      }
      render();
      const modal = qs.get('modal');
      if (modal === 'settings') openSettingsModal();
      else if (modal === 'archive') $('archiveModal').classList.remove('hidden');
    } catch {
      render();
    }
  } else {
    render();
  }
  postHost('ready');
})();
