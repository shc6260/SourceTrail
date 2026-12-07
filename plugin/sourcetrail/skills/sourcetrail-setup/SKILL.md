---
name: sourcetrail-setup
description: 프로젝트에서 SourceTrail MCP를 처음 쓸 때 프로젝트 루트에 .sourcetrail.json을 만든다. get_analysis_status·get_database_status가 솔루션이나 SQL 폴더가 지정되지 않았다고 알리거나, SQL·분석 도구가 폴더 미지정 오류를 내거나, 사용자가 SourceTrail 설정·분석 대상 지정을 요청할 때 사용한다.
---

# SourceTrail 프로젝트 설정

SourceTrail 서버는 세션을 연 폴더(프로젝트 루트)마다 따로 뜬다. 분석할 솔루션과 SQL 폴더는 프로젝트 루트의 `.sourcetrail.json`에서 읽는다.

```json
{ "Analysis": { "SolutionPath": "App.sln" }, "Database": { "SqlFolder": "Database\\Sql" } }
```

- 경로는 프로젝트 루트 기준 상대 경로로 쓴다.
- `SolutionPath`를 생략하면 루트에 `.sln`/`.slnx`/`.csproj`가 있을 때 루트를 분석한다.
- `SqlFolder`를 생략하면 SQL 도구를 쓰지 않는다.

## 순서

1. 프로젝트 루트에 `.sourcetrail.json`이 이미 있으면 내용을 보여 주고 바꿀지 묻는다.
2. 루트와 1~2단계 하위 폴더에서 `.sln`/`.slnx` 후보를 찾는다. 후보가 여럿이면 사용자에게 고르게 한다.
3. `.sql` 파일(프로시저·함수·뷰 정의)이 모인 폴더 후보를 찾는다. 없거나 불확실하면 사용자에게 묻고, SQL을 쓰지 않으면 생략한다.
4. 만들 내용을 보여 주고 확인을 받은 뒤 UTF-8(BOM 없음)로 저장한다.
5. 저장 후 `get_analysis_status`·`get_database_status`로 반영을 확인한다. 이미 떠 있는 서버에는 바로 반영되지 않을 수 있다. 상태 도구가 이전 설정을 보이면 새 세션을 열어 다시 확인하도록 안내한다.
