# Fixtures

- Demo: 가상의 WinForms → 인터페이스/Service → Repository → 설정된 Db 래퍼 흐름. Db는 빈 구현으로 DB에 연결하지 않습니다.
- Broken: 의도적으로 컴파일 오류가 있는 프로젝트. 부분 분석과 진단 검증에만 사용합니다.
- Relations: 의미 관계 색인(SourceTrail.Relations) 검증용. 오버로드, 인터페이스·override, delegate·이벤트 등록, 순환, 팬아웃, 바인딩 실패(Broken.cs의 의도적 오류 1건), Db 래퍼·TableAdapter 규칙, UTF-16 SQL 파일을 포함합니다. 테스트는 임시 폴더에 복사·restore한 뒤 수정합니다.

실제 업무 소스와 접속정보는 포함하지 않습니다.
