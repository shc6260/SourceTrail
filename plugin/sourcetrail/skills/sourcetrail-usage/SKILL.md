---
name: sourcetrail-usage
description: SourceTrail MCP(find_symbol, find_ui_actions, find_sql_object, find_procedure_usage 등)로 C# 코드·화면 이벤트·T-SQL 프로시저 구조를 조사할 때 도구 선택과 조회 순서를 정한다. SourceTrail 도구를 쓰는 조사를 시작할 때 사용한다.
---

# SourceTrail 사용 지침

프로젝트의 역할·쓰기·DB 접근 제한을 그대로 지킨다. 도구는 클라이언트가 보여 주는 전체 이름으로 부른다(플러그인으로 설치한 Claude Code: `mcp__plugin_sourcetrail_sourcetrail__get_relations`).

상태 도구나 SQL·분석 도구가 솔루션 또는 SQL 폴더가 지정되지 않았다고 알리면, 설정 파일을 직접 쓰지 말고 `sourcetrail-setup` 스킬로 `.sourcetrail.json`을 만든다.

## 시작 도구

| 아는 것 | 도구 |
|---|---|
| 화면의 버튼·동작 | `find_ui_actions` (예: `접수 저장`) |
| 화면 문구·문자열 | `search_text` (폴더·확장자로 좁힘) |
| C# 식별자·파일 | `find_symbol`, `get_symbol_overview` |
| 프로시저 정의·본문 | `find_sql_object`, `analyze_procedure` |
| 프로시저를 부르는 곳 | `find_procedure_usage` |
| 테이블·뷰를 쓰는 SQL | `find_sql_references` |
| 상속 관계 | `get_symbol_overview`의 `baseTypes`·`derivedTypes` (타입 id로 호출) |
| 한 메서드가 부르는 것 / 부르는 곳 | `get_relations` (Forward / Backward) |
| 시작과 도착을 둘 다 앎 | `trace_path` |

## 진행 규칙

1. C# 호출 흐름은 `find_symbol`이 준 관계 키를 `get_relations`에 넘겨 한 단계씩 따라간다. `find_database_calls`는 관계 색인이 없을 때만 보조로 쓴다.
2. MCP로 후보를 찾고, 필요한 원문에서 실제 이름·인수·조건을 확인한 뒤 다음 연결만 따라간다.
3. 반환된 id·키·원문을 그대로 재사용한다. 도구가 준 원문 구간을 Read나 다른 검색 도구로 다시 읽지 않고, 확인한 연결(예: `find_procedure_usage`가 준 호출 위치)을 다른 검색으로 재검증하지 않는다.
4. 이름이나 폴더를 짐작해 미리 검색하지 않는다.
5. `truncated`·`Partial`·`NotFound`·후보(Candidate)는 확인 필요로 적고, 찾지 않은 범위를 없다고 단정하지 않는다.
6. 요청한 근거를 확보하면 끝낸다. 범위를 넓히거나 사용처 전체 조사(`find_reference_candidates`)가 필요하면 먼저 묻는다.

## 원문 읽기

응답은 기본적으로 가볍게 받고, 왕복을 줄일 때만 한 번에 넓게 읽는다.

- C# 메서드 본문: `get_symbol_overview`에 `memberQuery`를 넣어 멤버 줄 번호를 먼저 얻고, 그 범위만 한 번에 읽는다. 위치를 짐작해 구간을 나눠 읽지 않는다.
- 프로시저: 기본은 `analyze_procedure`(정의 제외)로 의존성을 보고 필요한 부분만 읽는다. 본문 여러 곳을 넓게 봐야 하면 `includeDefinition: true`로 한 번에 받는다.
- 이어진 여러 구간은 나누지 않고 한 범위로 묶어 읽는다(`read_indexed_source`는 `maxChars`까지). `DiskMatches=false`이면 디스크 원문을 다시 확인한다.

## 주의

- `find_database_calls`: 메서드 하나만 조회한다. 자동 전체 추적(`maxDepth`·`maxMethods`)은 쓰지 않는다.
- 관계 색인 도구는 정적 관계이며 실행 증거가 아니다. 색인은 자동 갱신되지 않으므로, 색인 없음 안내가 나오거나 사용자가 요청할 때만 `prepare_relation_index`를 실행한다.
- `prepare_indexes`·reload·refresh를 조회 목적으로 반복하지 않는다.
- SQL은 로컬 파일로만 확인한다. 실제 DB 접속·실행은 하지 않는다.

## 결과

채팅에 결론, 파일·줄, 확인한 연결, 확인 필요 사항을 간단히 적는다. 보고서 파일과 상세 계측은 요청할 때만 만든다.
