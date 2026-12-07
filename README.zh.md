# Hacker News(paper)

[English](README.md) · 简体中文 · [日本語](README.ja.md) · [한국어](README.ko.md)

每天早晨把前一天 Hacker News 排名前 30 的文章翻译成中文，并像报纸头版一样呈现的网站。<br>
使用 ASP.NET 开发。

- 网站：<https://news.uvucorp.com>

![头版](src/screenshots/screenshot_main_cn.png)

## 为什么做这个

做这个网站，是为了不再频繁打开 Hacker News，把时间花在不断变动的新文章上。<br>
它像每天早晨送来的报纸一样，一天只更新一次，并采用报纸式的版面，方便快速阅读。

- 为了选出质量高的文章，从 HN 的 past 页面采集文章，那里前一天的排名已经固定。
- 对正文和评论做摘要，让读者能（尽可能）快地了解要点和见解。为了提高翻译和摘要的质量，今后会继续调整提示词。

## 组成部分

![文章页](src/screenshots/screenshot_middle_cn.png)

- 头版：按 HN 网站的排名展示文章。除 HN 排名外，还提供按分数和按评论数排列的榜单。
- 文章页：点击文章后，会先打开一个中间页面，而不是直接跳转到原文。页面上有原文摘要和 HN 评论的译文，点击标题或页面底部的链接即可前往原文。
- 评论区：按与 HN 评论区相同的顺序翻译前 30 条评论。同一条评论下的回复最多收录 2 条。

## 更新页面

在 Claude Code 中运行 `/hn-paper-update` 即可更新文章。

### 示例
```
// 生成最新日期的一期
/hn-paper-update

// 重新生成指定的一期（也用于给只有韩语的往期补上日语和中文）
/hn-paper-update 2026-10-04

// 重新生成指定的页面
/hn-paper-update 2026-10-04 49942706
```

## 说明

- 本网站提供 Hacker News 文章的翻译和摘要。各篇文章的版权归原出处所有。
- 采集时会排除 Show HN、分数低于 50 的文章，以及与排名更靠前的文章指向同一原文的重复文章。

## 许可证

- 源代码：[MIT](LICENSE)
- 随附字体：Pretendard 和 Sarasa Gothic SC 采用 [SIL Open Font License 1.1](https://openfontlicense.org)。
