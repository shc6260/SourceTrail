# 의미 관계 색인 (SourceTrail.Relations)

C# 솔루션과 SQL 폴더의 직접 관계를 미리 분석해 SQLite에 저장하는 라이브러리입니다. V2 1.0.0부터 MCP 도구 `prepare_relation_index`(생성·갱신), `get_relations`, `trace_path`, `read_indexed_source`로 노출하고, `find_symbol`·`get_symbol_overview`도 이 색인을 먼저 씁니다. 기능 검증은 픽스처(tests/Fixtures/Relations)에서 하고, 실제 레거시 .NET Framework 업무 솔루션으로 규모·성능을 확인했습니다.

## 흐름

1. `RelationIndexer.RefreshAsync`: MSBuildWorkspace로 솔루션을 열고(BuildHost), 문서 바이트를 직접 읽어 SHA256을 계산한 뒤 그 바이트로 Roslyn 의미 분석을 합니다.
2. 선언·관계·근거 위치·조건·규칙 연결·의존성을 SQLite(`Microsoft.Data.Sqlite`)에 저장합니다. 분석이 끝난 뒤 하나의 쓰기 트랜잭션으로 새 세대를 공개합니다.
3. `RelationSnapshot.Open`: 읽기 트랜잭션 하나로 공개된 세대만 봅니다. 관계·선언·저장 원문이 같은 세대에서 나옵니다.
4. `RelationQueries.GetRelations`(한 단계 정·역방향), `PathFinder.Find`(경로), `SourceExcerpts.Build/Read`(원문)는 저장된 관계만 사용하며 분석을 일으키지 않습니다.

## 데이터베이스

### 파일과 위치

| 항목 | 내용 |
|---|---|
| 형식 | SQLite 단일 파일(`Microsoft.Data.Sqlite`), WAL 저널 |
| 기본 위치 | `%LOCALAPPDATA%\SourceTrail\relations\<솔루션 전체 경로를 이름으로 바꾼 값>.db` |
| 위치 변경 | 설정 `Relations:DatabasePath` |
| 옆 파일 | `-wal`·`-shm`(SQLite WAL), `.validated`(무결성 검사를 통과한 파일 상태) |
| 스키마 버전 | `meta.schema_version` = 2. 다르면 다음 갱신에서 전체 재색인(`SchemaChanged`) |
| 손상 | 빈 결과가 아니라 `RelationIndexUnavailableException("Corrupt: ...")`. 다음 갱신에서 `.corrupt-<시각>`으로 옮기고 전체 재색인 |

### 구조

```mermaid
erDiagram
    generation ||--o{ file : "publishes"
    project ||--o{ file : "contains"
    content ||--o{ file : "content_hash"
    file ||--o{ declaration : "file"
    symbol ||--o{ declaration : "symbol_key"
    path ||--o{ relation : "owner_id"
    node ||--o{ relation : "from_id"
    node |o--o{ relation : "to_id (NULL = unresolved)"
    relation ||--o{ relation_candidate : "relation_id"
    path ||--o{ dep_symbol : "file_id"
    node ||--o{ dep_symbol : "key_id"
    path ||--o{ dep_name : "file_id"
```

- `node`·`path`는 관계·의존성에 반복되는 심볼 키와 파일 경로를 정수 id로 한 번만 저장합니다(스키마 2에서 도입, 파일 크기와 쓰기 시간 감소).
- `relation`의 `to_id`가 NULL이면 미해결 관계이고 `target_name`·`unresolved_reason`을 씁니다.
- 조회 인덱스: `relation(from_id, kind)`·`relation(to_id, kind)`(정·역방향 한 단계), `relation(owner_id)`(파일 단위 교체), `relation(target_name) WHERE to_id IS NULL`(같은 이름의 미해결 호출자), `symbol(name)`·`symbol(container)`(이름·멤버 조회), `declaration(file)`.

### 읽기·쓰기와 무결성 검사

- 쓰기: 분석이 끝난 뒤 하나의 쓰기 트랜잭션으로 새 세대를 공개합니다. 취소·실패는 롤백하고 기록만 남깁니다.
- 읽기: 도구 호출마다 읽기 전용 연결을 새로 열고(연결 풀 없음) 읽기 트랜잭션 하나로 공개된 세대만 봅니다. 쓰는 중에도 이전 세대를 계속 읽을 수 있습니다.
- 무결성 검사(`PRAGMA quick_check`)는 DB 파일 전체를 읽어 비쌉니다(약 600MB 기준 1.5초, 디스크 캐시가 비면 10초 이상). DB 파일 크기·수정 시각과 비어 있지 않은 WAL의 상태가 마지막 통과 때와 같으면 생략하고 스키마·메타 확인만 합니다.
  - 다른 읽기 연결이 만든 빈 WAL은 변경으로 보지 않습니다(동시 호출 때마다 재검사하던 문제 수정).
  - 통과한 상태를 `.validated`에 기록해, 서버를 다시 켜도 바뀌지 않은 DB는 검사하지 않습니다.

### 실제 업무 솔루션 규모 (2026-12-04 전체 색인)

| 항목 | 값 |
|---|---:|
| 프로젝트 | 36 |
| 분석 파일 | C# 2,576 · SQL 1,889 |
| 심볼 / 선언 | 211,905 / 208,846 |
| 관계 | 1,427,493 |
| 관계 출처 | 의미 분석 1,412,178 · WCF 계약 12,641 · DB 래퍼 1,616 · TableAdapter 1,058 |
| 바인딩 | Bound 1,412,147 · 규칙(NotApplicable) 15,315 · Unbound 18 · Candidates 13 |
| 증분 의존성 | 심볼 300,771 · 이름 465,851 · 규칙 파일 637 |
| DB 크기 | 약 575MB |
| 전체 색인 시간 | 472.8초 (솔루션 열기 9.5초, 해시 3.4초, SQL 읽기 3.6초, 의미 분석 418.3초, 쓰기 37.9초) |

일부 프로젝트는 COM 참조·x86 참조 불일치로 MSBuild 로드 진단이 남아 세대 상태가 `PublishedWithDiagnostics`였습니다. 해당 프로젝트 파일은 로드된 범위에서 분석합니다.
## 저장 단위

| 테이블 | 내용 |
|---|---|
| generation | 세대별 종류(Full/Incremental), 상태(Published, PublishedWithDiagnostics, Cancelled, Failed), 재분석 범위와 사유, 소요 시간 |
| file | 경로, 내용 해시, 분석 상태(Analyzed/Failed), 진단, 세대 |
| content | 분석 당시 원문(C#·SQL, gzip). 원문은 디스크가 아니라 여기서 반환합니다 |
| symbol / declaration | 심볼 키(어셈블리 + 문서 주석 ID), API 형태 해시, 선언 범위·본문 범위 |
| node / path | 관계에 쓰는 심볼 키·파일 경로를 정수 id로 한 번만 저장(스키마 2) |
| relation / relation_candidate | 소유 파일·출발·도착 id, 종류, 실행 의미, 바인딩 상태, 출처, 근거·문장 범위, 조건(없으면 NULL), 규칙 근거 위치, 후보 |
| dep_symbol / dep_name / dep_file | 증분 무효화용 의존성: 바인딩한 소스 심볼, 사용한 식별자 이름, 규칙이 읽은 파일 |
| project | 평가된 프로젝트 설정 지문(언어 버전, 전처리 기호, 컴파일 옵션, 참조 DLL 해시, 프로젝트 참조, analyzer config) |

직접 조회할 때는 텍스트 열로 펼친 뷰 `relation_v`(owner_file, from_key, to_key, conditions_json ...), `dep_symbol_v`, `dep_name_v`를 씁니다. 스키마 버전이 다르면 다음 갱신에서 전체 재색인(`SchemaChanged`)합니다.

## 관계의 두 축

- 바인딩(`binding`): Bound, Candidates(Roslyn 후보), Unbound(구문 보조 후보만 가능), NotApplicable(규칙).
- 실행 의미(`execution`): Call, DeferredCall(람다·로컬 함수 안), RuleCall, NonCall(참조·method group·이벤트 등록), Hierarchy.
- 출처(`provenance`): Semantic, Rule:ProcedureWrapper, Rule:TableAdapter, Rule:WcfContract.

`References`(NonCall)는 소스에 선언된 멤버만 저장합니다. 외부(메타데이터) 속성·필드·이벤트 참조는 경로 끝일 뿐이라 저장하지 않으며, 외부 메서드 호출은 그대로 저장합니다. `new EventHandler(OnClick)` 같은 대리자 생성은 생성 관계를 만들지 않고 안쪽 method group·람다를 각자의 관계로 기록합니다.

속성·인덱서의 get/set 접근자는 별도 실행 노드입니다(본문이 있는 접근자만). 읽기는 get, 단순 대입·객체 초기화·분해 대입·out 인수는 set, 복합 대입·`++`/`--`·ref 인수는 둘 다에 `AccessorCall`로 연결합니다. 자동 접근자는 속성에 대한 `References`(NonCall)입니다. 식 본문 속성(`=> ...`)의 본문은 get 접근자 소유입니다.

`StaticPath`는 모든 단계가 Bound·Call·Semantic일 때만입니다. 디스패치(override/구현), 규칙, 후보, 등록, 지연 호출이 하나라도 있으면 `CandidatePath`입니다. 어떤 경로도 런타임 실행 증거가 아닙니다.

## 프로젝트 규칙

모두 `RuleCall`·`NotApplicable`이며 컴파일러 바인딩이 아닙니다.

- Db 래퍼(`ProcedureWrapperRule`): 형식·메서드 이름이 같은 호출에서 프로시저 이름 인수를 읽습니다. `ParameterName`을 주면 그 이름의 매개변수가 있는 모든 오버로드에서 위치와 무관하게 찾고, 없으면 `ArgumentIndex` 위치입니다. 값은 상수, 또는 메서드 안에서 상수로 한 번만 대입되고 ref/out·증감이 없는 지역 변수(`string cmdText = "usp_x"; ... Execute(cmdText)`)입니다. null 상수 인수는 해당 명령을 보내지 않으므로 관계를 만들지 않습니다. 매개변수 이름에 Insert/Update/Delete가 있으면 RowState 조건(Added/Modified/Deleted)을 붙입니다.
- 인라인 SQL: 프로시저 이름 형태(`[schema].[name]`, 최대 4부분)가 아닌 문자열은 `InlineSql` 사유로 남기고 SQL 키를 만들지 않습니다(대상 이름은 공백 정리 후 80자). `EXEC name ...` 형태는 그 프로시저로 연결합니다.
- TableAdapter: `Update` 호출 → Insert/Update/DeleteCommand.CommandText(RowState 조건).
- WCF 계약(`Rule:WcfContract`): 키는 SOAP Action, 노드는 `wcf:<Action>`입니다.
  - 클라이언트: `ClientBase<T>` 파생 형식의 메서드 호출은 T(와 기반 인터페이스)의 `[OperationContract]` 중 그 메서드가 구현하는 것, 없으면 이름(X, XAsync, BeginX)이 같은 연산으로, `[ServiceContract]` 인터페이스 연산 직접 호출은 그 연산으로 `RuleServiceCall`을 만듭니다. Action은 명시값, 없으면 `Namespace(기본 http://tempuri.org/) + 계약 이름 + "/" + 연산 이름`(OperationContract.Name, AsyncPattern의 Begin·Task XAsync 접사 제거)입니다.
  - 서버: 생성된 프록시가 아닌(`[GeneratedCode]`·`ConfigurationName` 없음) `[ServiceContract]` 인터페이스 연산이 `wcf:<Action>`을 선언하고 `RuleServiceOperation`으로 계약 메서드에 연결합니다. 이후 구현 클래스는 디스패치(Implements)로 이어집니다. 프록시 내부 코드는 따라갈 필요가 없습니다.
  - 서버 계약이 색인에 없으면(다른 솔루션·ASMX 등) `wcf:` 노드에서 경로가 끝납니다.

## 탐색 모드

| 모드 | 허용 관계 |
|---|---|
| Calls | Call, DeferredCall, (옵션) RuleCall, 디스패치 후보 |
| CallsAndRegistrations | Calls + EventSubscribe·MethodGroupReference(Registration) |
| Hierarchy | Inherits, ImplementsInterface, Implements, Overrides |
| AllReferences | 모든 관계 |

정방향은 출발→도착, 역방향은 도착→출발입니다. 역방향은 후보 관계도 함께 보여 주고, 이름이 같은 미해결 관계를 `PossibleUnresolvedCaller`로 따로 반환합니다.

## 경로 결과

- 탐색: 1차는 정적 간선만, 2차는 모드가 허용하는 전체 간선입니다. 양쪽 끝에서 작은 frontier를 먼저 확장합니다. 픽스처의 팬아웃 사례에서는 정방향 BFS가 MaxVisited 100에서 실패했고, 같은 예산의 양방향 탐색은 경로를 찾았습니다.
- 한도: MaxDepth(경로 간선 수), MaxVisited(확장한 노드 수), TimeBudgetMs. 중단 시 `NotFound` + `LimitReached:*` + 미확장 frontier를 반환합니다.
- `NoPathInAnalyzedScope`: 한도 없이 끝났고 미해결·미분석·미색인 경계가 없음(외부 메타데이터 심볼은 경계로만 표시). 그 외는 `NotFound`와 사유(Unresolved, Unanalyzed, NotIndexed)입니다.

## 원문

- 필수: 각 단계의 호출 문장(CallSite), 규칙 근거 줄(RuleEvidence). 문맥: 시작·경유 메서드 본문, 대상 SQL 정의.
- 예산을 넘으면 `RequiredEvidenceExceedsBudget`입니다. 필수 조각 하나가 예산 전체보다 크면 첫 부분만 `Complete=false`와 다음 줄·열을 붙여 반환하고, 나머지는 `Pending`에 둡니다. `SourceExcerpts.Read`(기대 해시 지정)로 이어 읽습니다. 조용히 자르지 않습니다.
- 디스크 파일이 색인 이후 바뀌면 `DiskMatches=false`, `Stale=true`로 표시하고 색인 당시 원문을 반환합니다. 기대 해시가 현재 색인과 다르면 `IndexedVersionChanged`로 원문을 반환하지 않습니다.

## 증분 갱신

- 변경 판정은 내용 해시(SHA256)입니다. 수정 시각은 쓰지 않습니다.
- 바뀐 파일을 분석한 뒤 선언 API 형태(시그니처, 매개변수 이름, 수정자, 상수 값, 기본 인수, 특성, 기반 타입·인터페이스, get/set 접근자별 실행 여부)를 이전과 비교합니다. 바뀐 심볼에 의존하는 파일, 같은 이름을 쓰는 파일(오버로드·확장 메서드·새 타입으로 인한 재바인딩), 규칙이 읽은 파일이 바뀐 호출 측을 재분석하고, 고정점까지 반복합니다.
- 프로젝트 설정 지문이 바뀌거나 파일 분석이 실패하면 해당 프로젝트와 참조하는 프로젝트 전체를 보수적으로 재분석하고 범위와 사유를 세대에 기록합니다.
- 분석 설정(Db 래퍼 규칙 목록과 ParameterName, SQL 폴더 지정 여부·경로)의 지문을 메타에 저장합니다. 규칙의 추가·변경·제거나 SQL 폴더 변경은 영향 파일을 안전하게 좁힐 수 없으므로 전체 재분석(`FullBuild:AnalysisSettingsChanged`)합니다. 규칙 순서만 다르면 같은 설정입니다.
- 픽스처 테스트는 각 변경 뒤 증분 결과가 전체 재색인과 같은지 비교합니다.
- 취소·실패 시 트랜잭션을 롤백하고 Cancelled/Failed 기록만 남깁니다. 손상·스키마 불일치 DB는 빈 결과가 아니라 `RelationIndexUnavailableException`으로 보고하며, 다음 갱신에서 옆으로 옮기고 전체 재색인합니다.

## 지원하지 않는 범위

- TableAdapter의 Fill/SelectCommand, SqlCommand 생성자 규칙은 아직 없습니다. Update 이외의 Adapter 메서드는 일반 호출로만 남습니다.
- WCF: 설정 파일(Web.config 엔드포인트, 계약 이름 변경), ChannelFactory 직접 생성, ASMX(SoapHttpClientProtocol)는 다루지 않습니다. 같은 Action을 여러 서버 계약이 선언하면(화이트라벨 복제 등) 모두 후보로 이어집니다.
- 래퍼 인수 값 추적은 같은 메서드 안 단일 대입 지역 변수까지입니다. 필드·매개변수·문자열 연결·조건식으로 정한 이름은 `NonConstantProcedureName`입니다.
- 필드 초기화식은 필드 소유로 기록되며 생성자 경로와 연결하지 않습니다. 암시적 기반 생성자 호출, 로컬 함수 호출 자체, 연산자·변환 호출은 관계로 만들지 않습니다.
- 인터페이스 멤버를 기반 클래스 멤버가 구현하는 경우(파생 클래스가 인터페이스만 선언) Implements 관계가 누락될 수 있습니다.
- 인덱서 사용(`x[i]`)은 접근자 관계를 만들지 않습니다. 추상·인터페이스 속성 사용은 본문이 없어 `References`로 남으므로 속성 디스패치 경로는 찾지 않습니다.
- 여러 프로젝트에 링크된 파일은 첫 프로젝트 기준으로만 분석합니다.
- 프로젝트 로드 실패(Workspace Failure)는 세대 상태를 PublishedWithDiagnostics로 표시할 뿐, 해당 프로젝트 파일의 기존 행을 미분석으로 바꾸지 않습니다.
- 동적 SQL, SQL 내부 의존성 추적, 운영 DB 일치는 다루지 않습니다.
