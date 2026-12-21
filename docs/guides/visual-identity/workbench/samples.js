// 虚构的手记与项目。刷新页面即可复原，不读取或写入应用数据。
function makeSamples() {
  let next = 1
  const file = (name, body, parent = 0, space = 1) => ({
    id: next++, name, body, parent, space, versions: [], notes: []
  })
  const docs = [
    file(`步道笔记.md`, `# 步道笔记

记录走过的山路、季节变化和下次想去的地方。`),
    file(`溪谷环线.md`, `# 溪谷环线

![秋日的溪谷与木桥](溪谷.webp)

十月末，山谷里最后一片落叶松变成了金色。我们沿着溪水往北走，在第二道弯看见一座小石堆。

## 路线概览

| 路程 | 累计爬升 | 用时 | 路面 |
| --- | --- | --- | --- |
| 12.8 km | 620 m | 5 小时 20 分 | 林道、碎石 |

## 沿途记录

**木桥 · 08:40**　桥下的水很浅，可以看见石头上的青苔。过桥后沿右岸走，山坡背阴处还有薄霜。

**松林 · 10:15**　林间有一块平坦的花岗岩。坐下以后正好能看见对面的山脊。

## 下次出发前

- [x] 保存离线地图
- [ ] 补充水源位置
- [ ] 整理木桥附近的照片`, 1),
    file(`松林小径.md`, `# 松林小径

午后的斜光穿过松林，照在一段铺满树针的小路上。`, 1),
    file(`北坡观鸟.md`, `# 北坡观鸟

沿北坡的林缘坐了两小时，画下了五种不同的剪影。`, 1),
    file(`行前清单.md`, `# 行前清单

- [x] 查阅天气
- [ ] 确认返程车次`),
    file(`装备与维护.md`, `# 装备与维护

十一月换了登山杖脚垫。`),
    file(`自然观察.md`, `# 自然观察

溪谷秋季林相和林缘植物记录。`),
    file(`读书摘记.md`, `# 读书摘记

把喜欢的句子写在这里。`),
    file(`站点更新计划.md`, `# 站点更新计划

用四篇手记整理成一份秋季步道小册。`),
    file(`写作素材.md`, `# 写作素材

山野手记的选图和地图素材。`),
    file('溪谷.webp', '', 1),
    file('阅读计划.md', '# 阅读计划\n\n每周末挑一篇自然随笔。', 0, 2),
    { ...file('步道手卡.html', '在交互预览和批注视图之间切换，核对每一段的路程。', 0, 2), sample: 'HTML' },
    { ...file('秋季折页.pdf', '两页手记样张，包含山谷风景和行前清单。', 0, 2), sample: 'PDF' }
  ]
  const titles = ["补充水源位置","整理木桥附近的照片","校对溪谷环线里程","设计秋季手记封面","整理北坡观鸟记录","核对图注与拍摄时间","导出路线示意图","更新行前装备清单","整理松林小径初稿","保存离线地图"]
  docs[0].tags = ['徒步']
  docs[1].tags = ['徒步', '秋季']
  docs[2].tags = ['徒步']
  docs[3].tags = ['观鸟', '秋季']
  const valley = docs[1]
  valley.versions = [
    { label: '12 月 18 日  16:20', text: valley.body.replace('12.8 km', '约 13 km').split('## 下次')[0].trim() },
    { label: '12 月 14 日  09:34', text: valley.body.split('## 路线')[0].trim() }
  ]
  valley.notes = [{ quote: '第二道弯', text: '回看轨迹，给小石堆标个位置。', done: false }]
  const tasks = titles.map((title, i) => ({
    id: i + 1, project: 1, title, points: [2, 3, 2, 5, 3, 1, 3, 1, 5, 1][i],
    start: '2026-12-' + (10 + i), due: '2026-12-' + (21 + i),
    tag: ['资料', '摄影', '路线', '设计', '写作'][i % 5],
    phase: [1, 1, 0, 0, 2, 0, 1, 0, 2, 2][i],
    need: [1, 2, 1, 2, 3, 2, 1, 0, 3, 1][i],
    asset: i === 1 ? '溪谷.webp' : '',
    log: i === 1 ? ['已收集 6 张照片，待筛选。'] : [],
    doc: [2, 2, 2, 9, 4, 0, 1, 5, 3, 2][i],
    description: [
      '核对木桥到松林一段的两处补给点，更新路线图。', '选一张横幅照片留作扉页。',
      '根据离线轨迹校对累计爬升和用时。', '以溪谷的秋色为主，保留标题留白。',
      '把北坡笔记中的剪影按时间整理。', '统一校正图注的时区。',
      '准备印刷版与网页使用的小尺寸图。', '加上头灯和一件薄外套。',
      '整理松林里采集的声音和照片。', '在出发前确认地图可以离线打开。'
    ][i]
  }))
  return {
    docs, tasks,
    spaces: [{ id: 1, name: '山野手记' }, { id: 2, name: '阅读笔记' }],
    projects: [{ id: 1, name: '秋季步道小册', info: '第三辑', parent: 0 }],
    needs: [
      { id: 1, project: 1, title: '补全步道路线资料', description: '重新核对三条步道的全程与补给点。' },
      { id: 2, project: 1, title: '完成图文排版', description: '为每篇手记配图、编排封面和图注。' },
      { id: 3, project: 1, title: '整理自然观察手记', description: '收入松林和北坡两篇短文。' }
    ],
    releases: [{ id: 1, project: 1, name: '秋季步道小册 · 第三辑', date: '2026-12-31', site: 1 }],
    sites: [
      {
        id: 1, title: '山野手记', access: 0, active: 3, project: 1, rule: '',
        versions: [
          { id: 3, name: '补充沿途记录', file: 'trails-03.zip', date: '12 月 20 日  10:42' },
          { id: 2, name: '更新路线与里程', file: 'trails-02.zip', date: '12 月 17 日  16:20' },
          { id: 1, name: '秋季小册初稿', file: 'index.html', date: '12 月 10 日  09:34' }
        ]
      },
      { id: 2, title: '林间图鉴', access: 0, active: 0, project: 0, versions: [], rule: '' }
    ],
    rules: [{ name: '整理手记', text: '保留日期与地名。将待核对的路线数据单独列出。' }],
    shares: [],
    clients: [{ name: '书房电脑', kind: '桌面端' }, { name: '随行笔记本', kind: '命令行' }],
    sessions: [{ name: '当前浏览器', self: true }, { name: '手机浏览器' }],
    credentials: [{ name: '本地只读工具', access: '只读' }]
  }
}
