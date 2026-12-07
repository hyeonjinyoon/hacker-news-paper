# Hacker News(paper)

English · [简体中文](README.zh.md) · [日本語](README.ja.md) · [한국어](README.ko.md)

A site that translates the previous day's top 30 Hacker News stories into Chinese, Japanese and Korean every morning and shows them like the front page of a newspaper.<br>
Built with ASP.NET.

- Site: https://news.uvucorp.com

![Front page](src/screenshots/screenshot_main.png)

## Why it was built

It was built to stop visiting Hacker News again and again and spending time on a list of new stories that never stops changing.<br>
Like a newspaper delivered each morning, it is updated only once a day, and the newspaper layout makes it quick to read.

- To pick high-quality stories, it collects them from HN's past tab, where the previous day's ranking is fixed.
- It summarizes each article and its comments so that the key points and insights can be taken in as quickly as possible. The prompts will keep being adjusted to improve the translations and summaries.

## What's in it

![Story page](src/screenshots/screenshot_middle.png)

- Front page: shows the stories in HN rank order. Besides the HN ranking, there are also charts by points and by number of comments.
- Story page: clicking a story opens an in-between page before the source. It shows a summary of the source article and the translated HN comments, and the title or the link at the bottom leads to the source.
- Comments: the top 30 comments are translated in the same order as the HN thread. At most 2 replies to any one comment are included.

## Updating the pages

Running `/hn-paper-update` in Claude Code updates the stories.

### Examples
```
// Build the edition for the latest date
/hn-paper-update

// Rebuild a specific edition (also used to add Japanese and Chinese to a past edition that only has Korean)
/hn-paper-update 2026-10-04

// Rebuild a specific page
/hn-paper-update 2026-10-04 49942706
```

## Notes

- This site provides translations and summaries of Hacker News stories. The copyright of each story belongs to its original source.
- Show HN posts, stories with fewer than 50 points, and duplicates that point to the same source as a higher-ranked story are left out when stories are collected.

## License

- Source code: [MIT](LICENSE)
- Bundled fonts: Pretendard and Sarasa Gothic SC are under the [SIL Open Font License 1.1](https://openfontlicense.org).
