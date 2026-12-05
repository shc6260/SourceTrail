# 도구 사용

MCP 후보 검색 → 원문 확인 → 확인한 이름으로 MCP 재검색 순서입니다. 관계 색인 도구(`prepare_relation_index`·`trace_path`·`get_relations`·`read_indexed_source`)를 제외한 코드 결과는 텍스트·구문 후보이며 실행 관계를 확정하지 않습니다. 관계 색인은 컴파일러 바인딩 기반 정적 관계이며 역시 실행 증거는 아닙니다.

복사해서 사용하는 조사 프롬프트와 실행 순서는 [메인 README](../README.md)에 있습니다. 이미 원문으로 확인한 연결의 전체 사용처 조회를 추가하지 않으며, 조사 범위·방식을 늘려야 하면 먼저 확인합니다.

| 도구 | 용도와 주요 인자 |
|---|---|
| ping | 연결 확인 |
| prepare_indexes | 명시적 C#·UI·SQL 일괄 준비. rebuild 기본 false(증분), true(전체 재생성). 완료 후 HTTP 서버 재시작(stdio는 MCP 재연결). [사용법](index-preparation.md) |
| load_solution | solutionPath: 절대 소스 폴더 또는 .sln. 파일 목록만 먼저 준비. HTTP 공유 서버에서는 기본 차단 |
| get_analysis_status / reload_solution | 마지막 소스 색인 상태 / 파일 변경 대조 |
| find_ui_actions | query: 접수 저장 또는 접수저장, limit 기본 5 |
| find_event_handlers | file: C#·Designer 경로, query: 버튼·핸들러명 |
| search_text | text: 원문 문자열, directory: 알려진 폴더, extension: .cs·.Designer.cs·.config·.xml·.sql. 줄·열·미리보기는 ripgrep이 찾은 줄에서 바로 만듭니다 |
| find_symbol | query: 식별자·전체 선언명, offset/limit. 기본 20건. 관계 색인 우선(id는 관계 키), 없거나 못 찾으면 구문 색인(id는 64자리 소스 ID) |
| get_symbol_overview | symbol: 타입 id(관계 키 또는 소스 ID) 또는 절대 C# 파일, detail(기본 false), memberQuery(선택). 기본은 멤버별 id·name·symbolKind·line·signature만, detail=true는 전체 선언 정보. memberQuery는 멤버 이름 부분 일치(대소문자 무시)로 거름. 관계 색인 우선이며 baseTypes·derivedTypes(id·name·file·line)는 컴파일러가 확정한 상속 관계 |
| find_reference_candidates | symbol: find_symbol의 id(관계 키 또는 소스 ID). 같은 이름의 구문상 사용 후보 |
| find_procedure_usage | procedure: SQL 이름. C# 문자열 리터럴 후보(IsVerifiedCall=false)와, 이 프로시저를 EXEC하는 SQL 프로시저·위치(sqlCallers, 같은 offset/limit) |
| find_database_calls | symbol: 메서드 id(관계 키 또는 소스 ID)·전체 이름, limit 기본 20. 현재 메서드 DB 후보와 methodCandidates |
| select_database_source | mode: SqlFiles, sqlFolder: 로컬 SQL 폴더 절대 경로. HTTP 공유 서버에서는 기본 차단 |
| get_database_status / refresh_database_source | SQL 색인 상태 / 파일 변경 대조 |
| find_sql_references | name(테이블·뷰·프로시저·함수, `dbo.`·대괄호 유무 무시), limit 기본 30, offset. 이 객체를 참조하는 SQL 객체와 동작(INSERT·UPDATE·DELETE·MERGE·EXEC·SELECT·ForeignKey), 파일·줄. 대상 정의 스크립트가 없어도 참조 이름으로 찾음 |
| find_sql_object | query, offset/limit, locationsOnly 또는 includeDefinition. 이름이 정확히 같은 객체가 있으면 그것만 반환하고 나머지 부분 일치 수는 경고로 알림 |
| analyze_procedure | procedure, includeDefinition. SQL 정의 출처와 직접 참조 |
| prepare_relation_index | 인자 없음. 설정된 .sln·SQL 폴더·`Relations.ProcedureWrappers`로 관계 색인 생성·증분 갱신. 요약(재분석 수·사유·시간·진단)만 반환 |
| trace_path | start, target(메서드·프로시저·`wcf:<Action>`), mode(Calls 기본·CallsAndRegistrations·Hierarchy·AllReferences), budgetChars(기본 20000), includeContext(기본 true), maxDepth(기본 16). 경로 단계와 근거 원문 |
| get_relations | symbol, direction(Forward 기본·Backward), mode, includeExternal(기본 false), full(기본 false: 간단 모드). 한 단계 관계(상대 심볼·종류·바인딩·출처·조건·근거 줄)와 미해결 관계. 조회한 심볼과 파일은 한 번만 적음. 소스가 없는 프레임워크 호출은 externalOmitted 개수로만 알림(ADO.NET 직접 실행은 유지) |
| read_indexed_source | file, startLine, endLine, contentHash(선택), maxChars, startColumn. 색인 세대에 저장된 원문 이어 읽기 |

## 검색 범위와 반환 의미

- `search_text`는 기본적으로 로컬 ripgrep이 찾은 줄을 그대로 결과로 씁니다(파일을 다시 읽지 않음). 줄 번호는 ripgrep의 줄, 열·미리보기는 그 줄 텍스트에서 기존 규칙(대소문자 무시 첫 위치, 240자)으로 만듭니다. UTF-16 BOM 파일은 ripgrep이 직접 디코드합니다. UTF-32 BOM 파일과 줄바꿈이 CR만 있는 파일, 대소문자가 있는 비ASCII 문자(é, Σ 등)를 포함한 검색어는 기존처럼 .NET이 읽어 확인합니다. 숨김·gitignore 파일을 포함하고 기존 제외 폴더·확장자 규칙을 유지합니다. 전체 결과에서 offset/limit을 적용하므로 limit은 검색 조기 종료가 아닙니다.
- rg가 없거나 실행 오류·30초 대기 제한이 발생하면 기존 검색으로 대체합니다. 사용자 취소는 대체 검색을 시작하지 않습니다. 검색 엔진·대체 여부와 `text.ripgrep`/`text.scan` 구간은 서버 로그에서 확인합니다. 설정은 [MCP 등록 및 설정](mcp-registration.md)을 참고하세요.
- 전체 이름은 일치하는 파일명을 우선합니다. 범위를 끝까지 검색하지 않은 경우 경고를 반환하며 추가 선언이 없다는 뜻이 아닙니다. 미발견 시 소스 후보 범위를 넓힙니다. 광범위 문자열·이름 참조 검색은 큰 폴더에서 오래 걸릴 수 있습니다.
- CommandConfiguration은 현재 메서드에서 이름이 설정됐다는 뜻입니다. 미사용 변수·조건 분기·나중 변경을 원문에서 확인합니다.
- AdapterCommandCandidate는 이름·파일명이 일치하는 Adapter의 행 상태 설정입니다. 실제 타입·상속·전달 행 상태는 확인 필요입니다. 파일명으로 찾지 못하면 `class <Adapter>` 텍스트 검색으로 Adapter 파일을 찾습니다. 그래도 찾지 못한 Adapter는 unresolved로 남깁니다.
- AdapterSqlCandidate는 Adapter가 저장 프로시저 대신 SQL문(`INSERT INTO 테이블` 등)을 직접 설정한 경우입니다. 대상에는 명령과 테이블만 적습니다.
- `find_symbol`은 이름이 정확히 같은 선언이 있으면 그것만 반환하고, 이름 일부만 맞은 선언은 개수만 경고로 알립니다. `타입.멤버`가 0건이면 부모 타입을 최대 4단계까지 따라가 찾고 경고로 표시합니다. 관계 색인에서 답할 때는 컴파일러가 확정한 부모 타입을, 구문 색인으로 대체할 때는 소스에 적힌 부모 이름을 따라갑니다.
- `find_symbol`·`get_symbol_overview`가 관계 색인으로 답했는지는 warnings의 `From the relation index (generation N …)` 문구로 구분합니다. 관계 색인이 없거나, 이름을 못 찾거나, 찾은 파일이 색인 뒤에 바뀌었거나, 구문 소스 ID·색인 밖 파일을 넘기면 구문 색인으로 답합니다. 색인 뒤 새로 추가한 선언은 기존 선언이 있는 파일이 바뀐 경우에만 감지되므로, 많이 고친 뒤에는 `prepare_relation_index`를 다시 실행합니다.
- `get_symbol_overview`의 baseTypes는 직접 부모 타입입니다. 상속받은 멤버는 목록에 없습니다. derivedTypes는 이 타입을 직접 부모로 둔 타입입니다. 관계 색인으로 답하면 둘 다 컴파일러 바인딩이고, 구문 색인으로 대체하면 소스에 적힌 단순 이름으로 맞추므로 다른 네임스페이스의 같은 이름 타입이 섞일 수 있습니다. 타입 id(또는 타입이 하나인 파일)로 호출할 때만 derivedTypes를 조회합니다. 타입 id로 부르면 partial 타입의 모든 파일 멤버가 나오므로(Designer 필드 포함) 필요하면 memberQuery로 줄입니다.
- `find_sql_references`의 동작은 SQL 구문에서 읽은 증거입니다. SELECT는 FROM·JOIN 읽기 후보입니다. `UPDATE a ... FROM 테이블 a`·`DELETE a FROM 테이블 AS a`처럼 별칭이 대상이면 같은 문장의 FROM에서 실제 테이블을 찾아 UPDATE/DELETE로 분류하고 그 문장의 SELECT 중복은 남기지 않습니다(다른 별칭으로 JOIN한 같은 테이블은 SELECT로 남음). 대상이 CTE·임시 테이블이면 그 이름으로 기록하고 테이블 변수는 기록하지 않습니다. 별칭을 확정하지 못한 경우에만 경고가 붙습니다. 동적 SQL·실행 경로는 판단하지 않으며, 동작을 구분하지 못하면 Unknown과 경고를 반환합니다. 같은 객체가 여러 줄에서 참조하면 줄마다 한 건입니다.
- `find_ui_actions`는 일부 단어가 어느 화면에도 없어도 나머지 단어로 후보를 찾고, 쓰이지 않은 단어를 unmatchedTerms로 돌려줍니다. 동작 단어(저장·수정 등)는 반드시 버튼·핸들러와 맞아야 합니다. 두 글자 이상 한글 단어는 화면 제목·메뉴·버튼 문구의 합성어 안에서도 찾지만(결과 ⊂ 결과입력) 낱말 전체가 맞은 화면보다 뒤에 둡니다.
- methodCandidates의 다음 호출명을 선택해 선언·원문 검색을 이어갑니다. 자동 재귀 탐색은 하지 않습니다.
- 후보 목록이 limit에 걸리면 truncated를 확인하고 범위를 좁히거나 한도를 조정합니다.
- locationsOnly와 includeDefinition을 동시에 사용할 수 없습니다. SQL은 로컬 파일만 읽습니다.

## V2 1.0.0 변경

관계 색인 중심으로 바꾼 판을 SourceTrail V2로 부르고 버전을 1.0.0부터 다시 셉니다. MCP 이름(`sourcetrail`)·실행 파일·설정은 그대로입니다. 현재 관계 색인 대상은 `Analysis.SolutionPath`의 .sln 하나(Phase2.sln)입니다.

- `get_relations` 응답 정리: 조회한 심볼(`symbol`)과 주 파일(`file`)을 한 번만 적고, 각 단계에는 상대편 심볼(Forward는 대상, Backward는 호출자)만 적습니다. 단계 파일은 주 파일과 다를 때만, 저장된 관계의 양 끝(`storedFrom`·`storedTo`)은 탐색 방향과 다를 때(후보·디스패치)만 적습니다. 정보는 줄이지 않았습니다.
- `get_relations`의 프레임워크 호출 접기: 솔루션에 소스가 없는 대상(ToString, LINQ, DataTable 등)은 기본으로 목록에서 빼고 `externalOmitted` 개수와 `notice`로 알립니다. `includeExternal=true`면 모두 나옵니다. ADO.NET 직접 실행(`…Command.Execute*`, `…DataAdapter.Fill/Update`)과 규칙 연결(WCF·래퍼·TableAdapter)은 항상 남깁니다. 개수 상한은 두지 않았습니다.
- `trace_path`의 경로 단계도 같은 형식(중복 키 없이 단계별 from·to)으로 정리했습니다.
- `find_symbol`·`get_symbol_overview` 관계 색인 우선: 컴파일러가 확정한 선언·멤버·상속으로 답하고 id는 관계 키(`U2Check|M:Ns.Type.Method(System.Object)`)입니다. 이 id를 `get_relations`·`trace_path`에 그대로 넘기고, `find_reference_candidates`·`find_database_calls`도 받아 구문 색인 ID로 바꿔 씁니다. partial 타입은 한 항목이며 File·Line은 Designer가 아닌 파일 기준입니다. 속성·이벤트 접근자(get_/set_/add_/remove_)는 속성·이벤트로만 나옵니다.
- 대체 조건: 관계 색인 없음, 이름 미발견, 찾은 파일이 색인 뒤 변경, 구문 소스 ID·색인 밖 파일 입력이면 기존 구문 색인으로 답합니다.
- `get_relations` 간단 모드(기본): 단계를 감싼 조건문은 응답의 `conditions` 표에 한 번만 적고, 각 단계는 `if`에 그 번호(바깥 조건부터)를 적습니다. `execution`·`binding`·`provenance`·`nature`는 흔한 값(Call·Bound·Semantic 또는 규칙·Call 또는 Rule)이 아닐 때만, WCF 규칙 단계의 `detail`(wcf: 키와 같은 내용)과 심볼 `shape`는 뺍니다. `full=true`면 모든 단계에 모든 필드를 적습니다. Phase2 `ResultModelCore.fctSaveResult` Forward 기준 13,742자 → 7,513자(−45%), `ServiceForDolgoji.Set_SmartInfoReception` Forward 8,418자 → 6,236자(−26%).
- 사용 지침(`usage-guidelines.md`)을 7,964바이트에서 2,361바이트로 줄였습니다. 도구 설명과 README에 있는 내용은 빼고, 도구를 클라이언트의 전체 이름(Claude Code: `mcp__sourcetrail__…`)으로 부르라는 규칙을 넣었습니다(접두사 없이 불러 생기던 "No such tool available" 방지).
- 관계 DB 무결성 검사(quick_check)는 DB가 바뀌었을 때만 합니다. 동시에 연 다른 읽기 연결이 만든 빈 WAL은 변경으로 보지 않고(동시 호출 때 약 12초 재검사 방지), 통과한 파일 상태를 DB 옆 `.validated` 파일에 남겨 서버를 다시 켜도 바뀌지 않은 DB는 검사하지 않습니다. Phase2 서버 재시작 직후 첫 `get_relations` 21.0초 → 0.1초.

## 3.5 변경

기존 도구는 그대로이고 관계 색인 도구 4개를 추가했습니다. 기존 구문 색인과 별도의 SQLite 파일(기본 `%LOCALAPPDATA%\SourceTrail\relations\<솔루션 경로>.db`, `Relations.DatabasePath`로 변경)을 씁니다.

- `prepare_relation_index`: MSBuild로 솔루션을 열고 Roslyn 의미 분석으로 호출·생성·접근자·이벤트·상속·구현 관계와 규칙 연결을 저장합니다. 내용 해시 기준 증분이며 한 세대를 한 번에 공개합니다. 소스 파일은 읽기만 합니다.
- `trace_path`·`get_relations`·`read_indexed_source`: 공개된 세대만 읽습니다. 조회 중 분석을 하지 않습니다. 색인이 없으면 오류로 `prepare_relation_index` 실행을 안내합니다.
- 규칙: DB 래퍼(`Relations.ProcedureWrappers`: `TypeFullName`, `MethodName`, `ParameterName` 또는 `ArgumentIndex`), TableAdapter Update, WCF 계약(SOAP Action). 상세는 [의미 관계 색인](relation-index.md)을 참고하세요.

```json
"Relations": {
  "ProcedureWrappers": [
    { "TypeFullName": "DataAccessBlock.SQLCommon", "MethodName": "ExecuteDataTable", "ParameterName": "cmdText" },
    { "TypeFullName": "DataAccessBlock.SQLCommon", "MethodName": "ExecuteUpdate", "ParameterName": "cmdInsertText" }
  ]
}
```

## 3.4 변경

동작 유형별 비교에서 도구가 헤맨 네 곳을 보완했습니다. 도구 이름과 기존 필드명은 같고 필드·도구가 추가됐습니다.

- `search_text`: ripgrep이 찾은 줄을 그대로 결과로 사용합니다(후보 파일 재읽기 제거). 결과 줄·열·미리보기는 이전과 같습니다. UTF-16 BOM 파일은 ripgrep이 디코드하고, UTF-32 BOM·CR 단독 줄바꿈 파일·대소문자 있는 비ASCII 검색어만 기존 .NET 확인을 씁니다. SQL 폴더처럼 UTF-16 파일이 많은 곳에서 이전에 파일마다 읽던 시간이 사라집니다.
- `find_procedure_usage`: 응답에 `sqlCallers`(이 프로시저를 EXEC하는 SQL 프로시저·kind·file·line)와 `sqlCallerTotal`을 추가했습니다. 기존 C# 후보 필드는 그대로입니다. SQL 색인이 없거나 실패하면 경고만 추가됩니다.
- `find_sql_references`(새 도구): 지정한 테이블·뷰·프로시저·함수를 참조하는 SQL 객체와 동작(INSERT·UPDATE·DELETE·MERGE·EXEC·SELECT·ForeignKey), 파일·줄을 반환합니다. 대상 정의 스크립트가 없어도 동작하며 쓰기 동작을 먼저 정렬하고 `operationCounts`로 전체 동작 수를 알려 줍니다.
- `find_sql_references` 별칭 보정: UPDATE/DELETE 대상이 별칭이어도 같은 문장 FROM의 실제 테이블을 UPDATE/DELETE로 분류합니다. SQL 색인 캐시 버전을 `sql-index-5-alias-targets`로 올려 첫 SQL 조회 때 SQL만 다시 색인합니다(prepared-index는 유지).
- `get_symbol_overview`: `derivedTypes`(이 타입을 부모로 적은 타입의 id·name·file·line)와 선택 인자 `memberQuery`(멤버 이름 부분 일치)를 추가했습니다. memberQuery를 주지 않으면 이전과 같습니다.

## 3.3 변경

응답 크기를 줄였습니다. 도구 이름과 기존 필드명은 같고, 찾는 선언·화면·객체는 달라지지 않습니다.

- 공통: 결과 경고에서 구문 진단(최대 10건)을 뺐습니다. 진단은 `get_analysis_status`에서 확인합니다. 응답 JSON의 한글을 `\uXXXX`로 이스케이프하지 않고 그대로 보냅니다.
- `get_symbol_overview`: 기본 응답은 멤버별 `id`·`name`·`symbolKind`·`line`·`signature`만 담습니다. 파일 경로는 응답 최상위 `file`에 한 번만 적고, 다른 파일에 있는 멤버(partial 등)에만 멤버별 `file`을 붙입니다. `detail=true`를 주면 이전과 같은 전체 형식(namespace·fullName·project·file·containingType·isUi 포함)입니다.
- `find_sql_object`: 이름이 정확히 같은 객체(`dbo.` 유무·대소문자 무시)가 있으면 그것만 반환하고, 생략한 부분 일치 개수를 경고로 알립니다. 정확히 같은 이름이 없으면 이전처럼 부분 일치를 반환합니다. 비어 있는 `definition` 필드는 생략합니다(`includeDefinition=true`면 포함).
- `find_ui_actions`: 후보당 `evidence`를 3건까지만 반환하며 Handler·HandlerCall·EventBinding을 우선합니다. 후보에 `file`(핸들러 파일)을 한 번 적고, evidence의 `file`은 후보 `file`과 다를 때만 나옵니다.

## 3.2 변경

"검사 결과 저장" 조사에서 MCP가 막힌 네 곳을 보완했습니다. 도구 이름·인자는 같고, 응답에 필드가 추가됐습니다.

- `find_ui_actions`: 업무 문장에 화면에 없는 단어가 섞여도 후보를 찾고, 한글 합성어 안의 단어도 찾습니다. 응답에 unmatchedTerms를 추가했습니다. 세 단어 이상일 때는 많은 화면에 나오는 단어와 앞쪽 수식어의 점수를 낮춥니다.
- `find_symbol`: 이름이 정확히 같은 선언만 우선 반환합니다(`Set_InfoResult` 4,323건 → 68건). 부모 타입에 선언된 멤버를 찾습니다.
- `get_symbol_overview`: baseTypes를 추가했습니다.
- `find_database_calls`: 파일명이 다른 DataSet Designer 파일의 Adapter를 찾고, Adapter의 직접 SQL을 AdapterSqlCandidate로 반환합니다.

## 3.1 변경

- 클라이언트에 등록하는 브리지(`--bridge`)를 추가했습니다. 브리지는 공유 HTTP 서버가 없으면 켜고, 연결된 브리지가 모두 끝나면 서버가 10분 뒤 종료합니다. [HTTP 서버와 브리지](http-server.md)
- `find_procedure_usage`·`find_reference_candidates`는 ripgrep으로 이름이 들어 있는 C# 파일만 골라 읽습니다. 실제 업무 솔루션에서 프로시저 사용처 조회가 24~70초에서 0.2~1.6초로 줄었습니다. ripgrep이 없거나 실패하면 모든 파일을 읽는 기존 방식으로 동작합니다.
- 도구 이름·인자·응답 형식은 3.0과 같습니다.

## 3.0 변경

- 기본 실행 방식이 로컬 HTTP 상주 서버(`http://127.0.0.1:3920/mcp`)로 바뀌었습니다. stdio는 `--stdio`로 사용합니다. [HTTP 상주 서버](http-server.md)
- HTTP 공유 서버에서는 `load_solution`·`select_database_source`가 기본 차단됩니다. 한 클라이언트의 호출이 모든 클라이언트의 분석 대상을 바꾸기 때문입니다. `Server:AllowTargetChanges=true`로 허용할 수 있습니다.
- 도구 이름·인자·응답 형식은 2.0과 같습니다.

## 2.0 API 변경

- find_references는 find_reference_candidates로 대체했습니다. 실제 심볼 참조 판별이 아닙니다.
- trace_code_to_database, trace_procedure_to_ui, 두 compact 변형, trace_procedure_path는 제거했습니다.
- find_database_calls의 maxDepth/maxMethods와 압축 위치 응답을 제거했습니다. 현재 메서드 후보·파일·줄·다음 키워드만 반환합니다.
- LiveDatabase와 연결 문자열 설정은 제거했습니다.
- Ready는 파일 목록/검색 준비 상태입니다. 구문 진단은 실제 읽은 파일에 한정되며 CompilationErrors는 미평가(null 또는 생략)입니다.
