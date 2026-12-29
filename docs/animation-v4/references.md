# 流萤桌宠 V3 · 动作与换装参考研究

## 角色依据与证据边界

- [官方角色介绍](https://www.hoyolab.com/article/29770753)：角色以萨姆身份开玩笑，随后温柔道歉并正式介绍自己。提炼：坚定、温柔、略有俏皮感。已读取官方文字，不声称观看视频。
- [官方帕姆画廊《Firefly Type-IV, Activate!》](https://www.hoyolab.com/article/30028409)：文字明确描述左手画圆、右手挥至胸前。可作为“开工准备”的非战斗动作灵感，只使用原创手势，不重建游戏动画或变身资产。
- [正式服待机录像（WarbyGaming，2024-06-19）](https://www.youtube.com/watch?v=UI0x26sekSo)：两个待机片段分别 0:00、0:11。本人在浏览器中确认页面的实际游戏静帧为双手握在胸前的小装置、正视而柔和的专注表情和薄荷色光点；视频无法播放，未逐帧观察整段。社区关于风吹头发、看手机的描述仅辅证，不宣称已由正式服视频确认。
- [官方角色 PV《壳中萤火》](https://www.youtube.com/watch?v=eFXQqY3ia6k)、[千星纪游《此刻，在同一片星空下》](https://www.youtube.com/watch?v=qsBBZRNoP8s)、[动画短片《格拉默的余烬》](https://www.bilibili.com/video/BV1us421u7sp/)：已核对官方发布与叙事背景，未播放全片。角色是格拉默铁骑出身，但希望作为流萤而生活，因此错误后的动作应体现重新振作与克制，不能只有夸张悲伤或战斗姿态。
- [官方《Spring Missive》换装公告](https://hsr.hoyoverse.com/en-us/news/157441)、[官方短片](https://www.youtube.com/watch?v=mk1Z97Mh_-g)、[官方推广图](https://x.com/honkaistarrail/status/1936029598023585917)：官方文字写到风吹裙摆、停下回头时露出柔和的笑容。本人直接看到了推广图：白色水手风上衣、薄荷领结、灰色细格纹百褶裙、浅色长袜与深色鞋、银发发尾渐变，单脚轻提，头发和裙摆顺势飞扬，手持花束/提包。建议原创日常装借鉴其色彩、布料的次级运动及轻盈步态。
- [米游社分享的千星纪游截图](https://www.miyoushe.com/sr/article/53778320)：实际看到白灰配深色高领和胸肩角形嵌片的科幻驾驶服；属于动画截图，不是素材授权。建议军装用原创复古科幻制服（奶油白、灰橄榄、炭黑、少量薄荷描边，长裤长靴、友好非战斗）表达铁骑经历，保留角色头饰、脸、发尾渐变。
- [官方 Keeping Up With Star Rail 2.3 实机能力演示](https://www.youtube.com/watch?v=1Jct7Gt_-MA)：本次仅确认官方演示和其发布说明，未播放；桌宠不照搬游戏战斗、武器或变身特效。

## 根据真实代码功能设计的动画表

以项目 `src/UI/PetWindow.Actions.cs` 的 `ChooseAction`、`DrawActionPose`，`PetWindow.Physics.cs` 的 OnEnter/OnClick，`PetWindow.Life.cs` 的 `UpdateLifePose`，`PetWindow.Events.cs` 的工作/确认/离开状态，`PetWindow.Games.cs`、`PetWindow.Animation.cs` 的物理玩法和轨道光点为依据。以下为设计建议，不表示所有动作均已交付或集成。

| 真实触发或能力 | 推荐动作 | 目标实际独立姿态帧数 |
|---|---|---|
| 空闲 | 脚跟固定，肩胸慢呼吸，发尾与裙摆稍延迟；间歇眨眼/低头看向轻微移动的手 | 12–16 |
| 悬停问候、离开后回来 | 先注视，再回头微笑，抬掌轻挥两次，手放下，发尾归位 | 12–16 |
| 开工 | 非战斗版的左手画小圆、右手收胸，目光专注并转换到稳定工作姿势 | 10–12 |
| THINK | 垂眸看双手间的小薄荷色抽象状态符号，抬眼认真思考，微笑/眨眼；不复制游戏道具 | 12–16 |
| READ / TYPE | 眼睛扫描、手指翻页；或真实双手交替轻击键帽；身体、键盘与脚固定，仅局部表情手部变化 | 每种 12–16 |
| WAITING 真正等待授权 | 抬手示意、稍歪头保持期待、目光与用户交互、放手耐心等待；偶尔再提醒 | 12–16 |
| 成功 / 测试通过 | 蓄力屈膝、起跳/展开手臂、顶点收腿、发尾与裙摆滞后、下落、深膝缓冲、微笑恢复；可独立庆祝一次 | 12–16 |
| 错误 / 恢复 | 惊讶→稍低头皱眉→双手合拢/深呼吸→抬头振作→安心站姿；不要让真实错误被成功动画覆盖 | 12–16 |
| 摸头、睡眠 | 享受摸头时闭眼、微笑、捧脸、小幅点头；入睡缓慢坐/膝缩并舒缓呼吸，醒来舒展 | 每种 12–16 |
| 跑步/捉光球/子代理 | 接触→吸收重量→蹬地→腾空→另一腿接触；捉球前蹲下伸手、成功时收手站稳；萤火用运行时轨道表现真实子代理，不烘焙虚构数量 | 每方向 12–16，捉球 10–12 |

状态真实优先级不可因动画改变。等待明确审批才招手，测试完成不等于实际任务成功，摸头经验、养成存档、配置和事件桥均不改。用户之前不喜欢忙碌时整个人倾斜的姿势，工作期间仅局部动作。

## 可直接看的开源/同人动画参考

- [Lumi](https://github.com/springtiger07/codex-chibi-girl-pets/blob/main/Lumi/previews/jumping.gif)、[Miyu](https://github.com/springtiger07/codex-chibi-girl-pets/blob/main/Miyu/previews/jumping.gif)、[Karina 舞蹈姿态表](https://github.com/springtiger07/codex-chibi-girl-pets/blob/main/Karina/screenshots/dance-sheet.png)：同为 192×208 的 8×11 精灵图。已直接检查精灵图，并解析 GIF 实际帧时长。Lumi 五跳姿态为深蹲、蹬地伸腿、收腿顶点、下坠伸腿、深蹲落地；Miyu 的双臂展开、发尾滞后、闭眼开心增强庆祝可读性；Karina 八帧可见左右重心交换、挥手、wink、回中。参考肢体设计，不直接导入她们的帧。作者 Ryu JaeHyun；[明确分许可证：美术 CC BY 4.0，代码/文档 MIT](https://github.com/springtiger07/codex-chibi-girl-pets/blob/main/LICENSE.md)。
- [SpriteCanvas 步态](https://spritecanvas.com/walk-cycle-reference/) 与 [跳跃分解](https://spritecanvas.com/jump-animation/)：本人直接查看画面与分帧条。步态有明显接触、落地承重、蹬地、腾空和伸腿；八帧 Moss Knight 跳跃展示蓄力、起跳、上升、顶点、下降、伸腿、落地、恢复。[CC0 Moss Knight](https://spritecanvas.com/free-sprite-sheets/moss-knight/) 发布者声明 AI 辅助并逐帧整理，作为相位参考即可。
- [lkuliuying/agent-pet 的已确认角色预览](https://github.com/lkuliuying/agent-pet/blob/main/docs/firefly-2d-approved.png)：本人直接看到了三分之四侧视的流萤坐在独立米色/薄荷键盘后，真实手指放置与姿态；[资源说明](https://github.com/lkuliuying/agent-pet/blob/main/assets/firefly/README.md) 说明采用原创生成同人图，非游戏导出，分身体、双前臂、表情、独立键盘；未发现根许可证，不复制资产或代码。借鉴“真实手部和局部表情独立、键盘不抖动”。
- [Noelune/liuying-desktop-pet](https://github.com/Noelune/liuying-desktop-pet)：MIT WPF 项目。查看了实际 `assets/manifest.json`、`关键帧动画.cs` 和提示词，其跑步每方向只有两张姿态，平滑效果来自整图几何插值；交互、时间段、睡眠行为可参考，但不是高真实帧数范例，V3 不复刻全身变形思路。

所有官方游戏画面、同人图、动画和角色权利归相应权利人；上述例子仅作观察与动作/服装设计启发，不从视频、游戏、GIF或其他作品提取重绘像素，不把同人作品当作无条件可再分发素材。
