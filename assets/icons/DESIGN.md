# 插件 Logo 设计规范（基于 ui-ux-pro-max）

- **风格定位**：`Flat Design` + `Minimalism & Swiss Style`（纯平面 2D 几何、零渐变、零阴影、零发光滤镜、网格对齐）
- **画布规格**：SVG `512×512` → 导出透明圆角 `256×256` PNG（`rx="108"` 圆角方标，安全区 `96–416`）
- **统一描边**：`24px`（圆头圆角 `round`），确保在卫月 `/xlplugins` 小尺寸（48×48）下仍清晰可辨

## 色彩令牌

| 用途 | 色值 | 相对 `#0F172A` 对比度 | 来源 |
| :--- | :--- | :--- | :--- |
| 背景底座 | `#0F172A` | — | Ride Hailing / Developer Tool |
| 边框描边 | `#334155` | — | Ride Hailing / Developer Tool |
| 副线条与高光图形 | `#F8FAFC` | 17.1:1 | Developer Tool Foreground |
| `CityAether` 主色 | `#0EA5E9` | 6.7:1 | Navigation Blue |
| `QuestNavCN` 主色 | `#F97316` | 6.5:1 | Hyperlocal / Local Events Orange |
| `NpcNavigator` 主色 | `#10B981` | 7.2:1 | Hyperlocal Location Green |
| `BackgroundSaver` 主色 | `#A78BFA` | 6.6:1 | 节能紫 |
| `AutoBeggar` 主色 | `#FBBF24` | 11.3:1 | 金币黄 |
| `WalkParade` 主色 | `#FB7185` | 7.2:1 | 玫红 |

## 图标语义

- `city-aether.svg`：实心菱形以太水晶 + 内部菱形镂空 + 单道简洁风脉弧线
- `quest-nav.svg`：实心任务菱形信标 + 四角星指北针 + 单道虚线搜索圈与路线点
- `npc-navigator.svg`：实心定位水滴图钉 + 简洁人物半身剪影 + 底部定位基准弧
- `background-saver.svg`：紫色显示器与节能叶片，白色支架和叶脉
- `auto-beggar.svg`：金色落币（菱形镂空）与白色讨钱碗，金色碗沿
- `walk-parade.svg`：玫红顺时针行进圆环箭头与中心白色菱形水晶
