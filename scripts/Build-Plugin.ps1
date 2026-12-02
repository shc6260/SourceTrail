<#
.SYNOPSIS
  plugin/sourcetrail 을 Claude Code·Codex 플러그인으로 조립한다.
.DESCRIPTION
  1. SourceTrail.Mcp.csproj 의 <Version> 을 읽는다.
  2. SourceTrail.Mcp·SourceTrail.Launcher 를 plugin/sourcetrail/server 에 새로 게시한다(appsettings.json 제외).
  3. docs/usage-guidelines.md 로 skills/sourcetrail-usage/SKILL.md 를 만든다.
  4. 두 plugin.json 의 version 과 .codex.mcp.json 의 설치 경로 버전을 맞춘다.
  결과(plugin/sourcetrail 전체)는 커밋한다. 동료는 이 저장소를 마켓플레이스로 추가해 설치한다.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$plugin = Join-Path $root 'plugin\sourcetrail'
$server = Join-Path $plugin 'server'
$utf8 = New-Object System.Text.UTF8Encoding($false)

[xml]$csproj = Get-Content -Raw -Encoding UTF8 (Join-Path $root 'src\SourceTrail.Mcp\SourceTrail.Mcp.csproj')
$version = ($csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { throw 'SourceTrail.Mcp.csproj 에서 <Version> 을 찾지 못했습니다.' }
Write-Host "SourceTrail $version 플러그인 조립"

if (Test-Path $server) { Remove-Item -Recurse -Force $server }
foreach ($project in 'SourceTrail.Mcp', 'SourceTrail.Launcher') {
    dotnet publish (Join-Path $root "src\$project\$project.csproj") -c $Configuration -o $server --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "$project 게시 실패" }
}
Get-ChildItem $server -Filter 'appsettings*.json' |
    Where-Object { $_.Name -ne 'appsettings.example.json' } |
    Remove-Item -Force

$guidelines = [IO.File]::ReadAllText((Join-Path $root 'docs\usage-guidelines.md'), $utf8)
$guidelines = ($guidelines -split '(?m)^## 프로젝트 지침에 연결하기')[0].TrimEnd()
$guidelines = $guidelines -replace '\[설치와 색인 안내\]\(\.\./README\.md\)', 'SourceTrail 저장소 README의 설치와 색인 안내'
$skill = @"
---
name: sourcetrail-usage
description: SourceTrail MCP(find_symbol, find_ui_actions, find_sql_object, find_procedure_usage 등)로 C# 코드·화면 이벤트·T-SQL 프로시저 구조를 조사할 때 도구 선택과 조회 순서를 정한다. SourceTrail 도구를 쓰는 조사를 시작할 때 사용한다.
---

$guidelines
"@
$skillDir = Join-Path $plugin 'skills\sourcetrail-usage'
New-Item -ItemType Directory -Force $skillDir | Out-Null
[IO.File]::WriteAllText((Join-Path $skillDir 'SKILL.md'), ($skill -replace "`r?`n", "`r`n") + "`r`n", $utf8)

foreach ($manifest in '.claude-plugin\plugin.json', '.codex-plugin\plugin.json') {
    $path = Join-Path $plugin $manifest
    $text = [IO.File]::ReadAllText($path, $utf8)
    $text = [regex]::Replace($text, '"version"\s*:\s*"[^"]*"', "`"version`": `"$version`"")
    [IO.File]::WriteAllText($path, $text, $utf8)
}
$codexMcp = Join-Path $plugin '.codex.mcp.json'
$text = [IO.File]::ReadAllText($codexMcp, $utf8)
$text = [regex]::Replace($text, '(\\\\sourcetrail\\\\sourcetrail\\\\)[^\\]+(\\\\server\\\\)', "`${1}$version`${2}")
[IO.File]::WriteAllText($codexMcp, $text, $utf8)

$size = (Get-ChildItem -Recurse -File $server | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("완료: {0} ({1:N1} MB)" -f $plugin, $size)
