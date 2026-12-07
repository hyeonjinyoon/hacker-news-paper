# Hacker News(paper)

[English](README.md) · [简体中文](README.zh.md) · [日本語](README.ja.md) · 한국어

전날 Hacker News의 상위 30개 글을 매일 아침 한국어로 번역해, 신문 1면처럼 보여 주는 사이트입니다.<br>
ASP.NET으로 개발되었습니다.

- 사이트 : https://news.uvucorp.com

![Screenshot1](src/screenshots/screenshot_main.png)

## 왜 만들었는가

Hacker News에 자주 접속하며 상시 변동되는 신규 글들에 시간을 쓰지 않기 위해 개발되었습니다. <br>
매일 아침 배송되는 신문처럼 한 번만 업데이트되며 빠르게 읽을 수 있도록 신문 형태의 레이아웃을 제공합니다.

- 품질이 높은 글 선정을 위해 전날 기준으로 고정된 HN의 past 탭을 이용해 글을 수집합니다.
- 본문과 댓글을 요약해 핵심 내용과 인사이트를 (최대한) 빠르게 알 수 있도록 구현했습니다, 번역과 요약의 경우 더 나은 품질을 위해 계속 프롬프트를 조정할 예정입니다.

## 구성 요소

![Screenshot2](src/screenshots/screenshot_middle.png)

- 1면: HN 사이트의 순위대로 기사를 보여줍니다. HN 순위 외에 포인트순, 댓글순으로도 차트를 제공합니다.
- 기사 페이지: 기사를 누르면 원문으로 가기 전 중간 페이지가 열립니다. 원문 요약과 HN 댓글 번역이 나오고, 제목 또는 하단의 링크를 눌러 원문으로 이동할 수 있습니다.
- 댓글란: HN 댓글란과 같은 순서로 상위 30개 댓글을 번역합니다. 같은 댓글에 달린 답글은 2개까지만 포함합니다.

## 페이지 업데이트

Claude Code에서 `/hn-paper-update` 프롬프트 실행 시 기사 업데이트를 실행합니다.

### 예시
```
// 최신 날짜의 호 생성
/hn-paper-update

// 특정 호 재생성 (한국어만 있는 지난 호에 일본어·중국어를 채울 때도 사용)
/hn-paper-update 2026-10-04

// 특정 페이지 재생성
/hn-paper-update 2026-10-04 49942706
```

## 참고

- 이 사이트는 Hacker News의 글 번역과 요약을 제공합니다. 각 글의 저작권은 원 출처에 있습니다.
- Show HN, 포인트가 50점 미만인 글, 앞 순위 글과 같은 원문을 가리키는 중복 글은 제외한 뒤 글을 수집합니다.

## 라이선스

- 소스 코드: [MIT](LICENSE)
- 함께 들어 있는 글꼴: Pretendard와 Sarasa Gothic SC는 [SIL Open Font License 1.1](https://openfontlicense.org)을 따릅니다.