try {
  // 首帧就给出布局等级，避免手机端先按桌面三栏渲染再跳成单列。
  var width = window.innerWidth
  var height = window.innerHeight
  var coarse = window.matchMedia && window.matchMedia('(pointer: coarse)').matches
  var level = width <= 760 ? 'compact' : width < 1024 ? 'medium' : 'wide'
  if (level === 'medium' && coarse && height < 520) level = 'compact'
  document.documentElement.dataset.layout = level
} catch { /* 布局状态由 layout.ts 稍后接管 */ }
