# MCP Hub

**本機自架的 MCP 聚合器,附 macOS 與 Windows 原生 app。**

Claude 只連 **一個** Hub,Hub 把多台下游 MCP server 的工具合併曝露出來;
app 負責開關、歸類、加密金鑰、看每一次呼叫的記錄。

> *A local-first MCP aggregator with native macOS and Windows apps.
> Connect Claude to one hub instead of a dozen servers.*

定位是**基礎設施**,重點是便利性。各自部署 —— 你跑你自己的 Hub,
資料只留在你的機器上,不經手別人的流量或金鑰。

[![CI](https://github.com/juinwei7/MCP-Hub/actions/workflows/ci.yml/badge.svg)](https://github.com/juinwei7/MCP-Hub/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

---

## 為什麼要它

沒有 Hub:每接一個 MCP server 就要在 Claude 設定裡多一段,金鑰散落各處、難以總覽。

```
Claude ── redmine MCP
       ── git MCP
       ── fetch MCP
       ── 自訂 API…
```

有 Hub:Claude 只連 Hub,其餘都在 app 裡開關、歸類、看 log。

```
Claude ── MCP Hub ── redmine MCP(http)
                  ── git MCP(stdio)
                  ── fetch MCP(stdio)
                  ── 自訂 API(把 HTTP API 包成工具)
```

Hub 的雙角色:**對 Claude 是 MCP Server;對下游是 MCP Client**(連上就自動抓工具)。

---

## 安裝

到 [Releases](https://github.com/juinwei7/MCP-Hub/releases) 下載。
**不需要先裝 Python 或 .NET** —— runtime 都內附在裡面。

| 平台 | 檔案 | 需求 |
|---|---|---|
| macOS(Apple Silicon) | `MCP-Hub-<版本>-arm64.dmg`(約 19 MB) | macOS 14+ |
| Windows(x64) | `MCP-Hub-<版本>-win-x64.zip` | Windows 10 1809+ |

**第一次打開會被系統擋下來**,因為沒有付費的程式碼簽章:

- macOS 會說「已損毀」。它沒有損毀 —— 是沒有可驗證的開發者身分。拖進 `Applications` 後執行一次:
  ```bash
  xattr -dr com.apple.quarantine "/Applications/MCP Hub.app"
  ```
- Windows 的 SmartScreen 會攔:按「其他資訊」→「仍要執行」。

Intel Mac 沒有預先打包的版本(GitHub 的免費 Intel runner 已退役),要的話在 Intel 機器上自己建:`cd macos && make dist`。

### 接進 AI client

開啟 app → **設定 → 一般 → 接進 AI client**,按「接上」。app 會直接寫進對方的
設定檔,不用自己貼指令。

| 目標 | 設定檔 |
|---|---|
| Claude Desktop | `claude_desktop_config.json` |
| Claude Code | `~/.claude.json` |
| Codex CLI | `~/.codex/config.toml` |

寫入前會先備份,而且**只動 `my-hub` 那一段** —— 你原本的設定、註解、其他 MCP
server 都原樣保留。Codex 的 TOML 是用文字層級增修的,不是整份讀成 dict 再寫回去
(那會把註解全弄丟)。

也可以手動貼指令,同一頁下方有。但**別自己打** —— 那串帶著 `PYTHONPATH`、
`MCP_HUB_DB`、`MCP_HUB_KEY` 三個環境變數,少任何一個,聚合器就會去讀另一份空的
資料庫,你在 app 裡的設定一個都不會生效,而且**不會有任何錯誤訊息**,
只是「工具怎麼都沒出現」。

### 加第一台下游

開 app → **下游** → **新增下游**。填名稱與網址(或 stdio 的指令)存檔,它會自己在背景連線:
那一列先寫「連線中…」,連上就變成綠色色條、顯示抓到幾個工具;連不上會寫出原因,
旁邊直接有「編輯」「重新檢查」。

已經在 Claude 裡設定過 MCP server 的話,**設定 → 匯入下游**可以直接把它們
讀進來,不用一台台重打。

---

## 功能

- **聚合下游** —— 遠端 **HTTP** 與本機 **stdio** 兩種 MCP server,工具以 `下游__工具名` 命名空間合併曝露。
- **自訂工具** —— 把任意 HTTP API 包成 MCP 工具(URL / 參數 / headers),或從 **OpenAPI** 規格匯入。
- **複合工具** —— 依序串起多個工具,Claude 呼叫一次就拿到全部結果。
- **總開關** —— 一個動作讓整個 Hub 停供。它**不動**每台下游的啟用狀態,恢復時你原本的開關還在。
- **人工確認** —— 把危險工具標成「需確認」,呼叫時走對話內確認或票券核准。
- **本機檔案參數** —— 下游在 inputSchema 用 `"contentEncoding": "base64"` 標出檔案欄位,AI 那邊就改填本機路徑,
  Hub 轉發時讀檔換成 base64(單檔 25 MB 內);呼叫記錄只留路徑。不然 AI 得自己把整個檔案的 base64 打出來。
- **金鑰靜態加密** —— bearer token / env / headers / OAuth token 以 Fernet 加密存 SQLite,金鑰另存 `.secret_key`。
- **健康監測** —— 背景定時檢查下游,狀態以列首色條呈現,支援一鍵「全部檢查」。新增、編輯、檢查都在背景連線,
  畫面即時顯示「連線中…」與結果(後端以 SSE 推送,不必等輪詢)。
- **OAuth 2.1 + PKCE** —— 動態註冊(DCR)、自動換新 token。授權伺服器忘了我們的
  註冊時,可以「清除授權」重跑一次註冊,不必刪掉整台下游。
- **呼叫記錄** —— 每次經 Hub 的呼叫都入庫,可分頁、只看錯誤。
- **匯入 / 匯出** —— 讀 Claude Desktop / Claude Code 的設定匯入,或貼 mcpServers JSON;匯出預設**不含**金鑰。

### 兩個 app 的差異

後端完全共用,介面各自原生。目前 Windows 少幾樣:

| | macOS | Windows |
|---|:---:|:---:|
| 下游 / 工具 / 記錄 / 待確認 | ● | ● |
| 自訂工具、複合工具 | ● | ● |
| 匯入下游、分類、匯出 | ● | ● |
| 總開關(選單列 + 視窗) | ● | ● |
| OAuth 授權 | ● | ● |
| 一鍵接進 Claude / Codex | ● | ● |
| 全域快捷鍵(⌃⌥⌘P 切換暫停) | ● | ○ |
| OpenAPI 匯入、服務目錄 | ● | ○ |
| Skill 調適與匯出 | ● | ○ |
| 系統通知 | 需簽章 | ○ |

> Windows app 的「下游」頁在 Windows 11(ARM64)上實際操作過一輪:新增、編輯、檢查、
> 全部檢查、刪除、開關、貼上 token、淺色 / 深色。其他頁(工具、記錄、自訂 / 複合工具、設定)
> 的互動還只經過編譯器與型別檢查,邏輯有單元測試(含 Job Object 的實機驗證)。
> 遇到問題請附上 `%LOCALAPPDATA%\MCP Hub\crash.log`。

---

## 從原始碼跑

```bash
./start.sh
```

建 `.venv`、裝依賴、啟動後端。**這條路沒有圖形介面** —— 適合沒有桌面的機器,或開發後端時要看即時 log。其他部署方式見 **[DEPLOY.md](DEPLOY.md)**。

自己建 app:

```bash
cd macos   && make dist    # 產出 build/MCP Hub.app(內附 Python)
cd windows && dotnet publish MCPHub.App/MCPHub.App.csproj -c Release -r win-x64 --self-contained
             pwsh -File scripts/bundle-backend.ps1 -Dest MCPHub.App/bin/Release/net8.0-windows/win-x64/publish
```

---

## 兩個角色

| 角色 | 指令 | 說明 |
|------|------|------|
| 後端 | `python -m gateway.web` | JSON API + 背景健康檢查;app 會自己啟動它 |
| 聚合器(給 Claude) | `python -m gateway.hub_server` | 以 stdio 被 Claude 啟動,曝露合併後的工具 |

兩者共用同一份 `actions.db`,改完即時生效 —— 這也是那兩個環境變數非帶不可的原因。

```
Claude ─► hub_server(讀 DB、握下游連線、轉發、記 log)  ─┐
                                                        ├─► actions.db
原生 app ─► JSON API(加 / 開關 server、看 log)          ─┘
```

---

## 專案結構

```
gateway/            後端(Python)—— 兩個 app 共用
├── web.py          FastAPI:掛 JSON API、健康檢查、OAuth callback
├── hub_server.py   對 Claude 的聚合 MCP Server(stdio)
├── hub.py          單次連線 helper(開 session / 抓工具 / 健檢)
├── pool.py         下游常駐連線池(actor-per-connection,處理 anyio cancel-scope)
├── store.py        SQLite 狀態儲存(下游 / 工具 / log / 分類 / OAuth / 設定)
├── crypto.py       金鑰靜態加密(Fernet)
├── custom.py       自訂工具:把 HTTP API 包成 MCP 工具
├── composite.py    複合工具:多步驟串接
├── openapi.py      OpenAPI 規格匯入
├── auth.py         OAuth 2.1 + PKCE 授權
├── clients.py      把 Hub 寫進 Claude / Codex 的設定檔
└── api*.py         JSON API(下游 / 工具 / 匯入匯出)
macos/              SwiftUI app + 打包腳本(make dist / make sign)
windows/            WPF app(MCPHub.App)+ 可測試的 Core(MCPHub.Core)
tests/              Python 測試(標準庫 unittest,免裝 pytest)
```

---

## 環境變數

| 變數 | 預設 | 說明 |
|------|------|------|
| `MCP_HUB_HOST` | `127.0.0.1` | 後端監聽位址(預設只綁本機) |
| `MCP_HUB_PORT` | `8765` | 後端 port(OAuth redirect_uri 綁在上面,不建議改) |
| `MCP_HUB_DB` | `actions.db` | SQLite 路徑 |
| `MCP_HUB_KEY` | `.secret_key` | 加密金鑰檔路徑 |
| `MCP_HUB_PROBE_TIMEOUT` | `20` | 連一次下游、抓工具的上限(秒) |

app 會把 `MCP_HUB_DB`、`MCP_HUB_KEY` 指向自己的資料目錄:
macOS `~/Library/Application Support/MCP Hub/`、Windows `%LOCALAPPDATA%\MCP Hub\`。

---

## 開發

```bash
./.venv/bin/python -m unittest discover -s tests    # Python:217
cd macos   && make test                             # Swift 29 + 生命週期驗收 10
cd windows && dotnet test MCPHub.Core.Tests/...     # .NET:72(Job Object、TcpTable 那 8 個要在 Windows 上跑)
```

Python 測試涵蓋 store CRUD、金鑰加解密、每個 API 端點的成功與失敗路徑、**密鑰不會出現在任何回應中**、路由防呆(自動偵測參數路由遮蔽字面路由),以及**下游壞掉時 Hub 不會跟著斷線**(見 `tests/test_pool.py`)。用臨時 DB / 金鑰,不污染正式資料。

`make test` 會實際啟動 app、殺掉程序、檢查有無殘留 —— 孤兒程序是這個專案真實發生過的問題。

### CI

每次 push 跑七個 job:

- 後端測試在 **Linux / macOS / Windows** 三平台各跑一次,而且從 `requirements.txt` **從零安裝** ——「本機剛好裝過」的依賴會當場被抓出來(`jinja2` 就是這樣現形的)。
- 金鑰檔權限**實機驗證**:POSIX 檢查權限位元,Windows 解析 ACL。
- macOS app 的生命週期驗收。
- Windows client 的 **Job Object 實機驗證**:起真的子程序、關掉 job、確認被作業系統收掉。孤兒程序是這個專案真實發生過的問題。

推一個 `v*` 的 tag 就發版:驗證 → 打包兩個平台 → 建 GitHub Release。

---

## 安全備註

- JSON API 需要 token(app 啟動時隨機產生,不落地),且只綁 `127.0.0.1`。
- `.secret_key` 是解開 DB 內密鑰的金鑰,**請單獨備份**;遺失則 token 解不回來。`.gitignore` 已擋掉它與 `actions.db`。權限在 macOS / Linux 設為 0600,Windows 改用 ACL(`icacls`)—— `os.chmod` 在 Windows 只認 read-only 旗標,照抄等於沒保護。
- OAuth 授權一律開系統瀏覽器,不用內嵌 webview:webview 看起來比較整合,但使用者沒辦法確認網址列,那正是釣魚最愛的形狀。
- 匯出設定預設**不含**金鑰。匯出檔很容易被順手貼到別的地方。
- 本機檔案參數會照 AI 給的路徑讀你讀得到的任何檔案,送給宣告那個欄位的下游。等於讓那台下游拿得到本機檔案 —— 不信任的下游別開,或把那支工具設成「需確認」,確認框會顯示路徑。
- 匯出含本機絕對路徑(stdio 下游),搬機器可能要改(匯出檔內已附 `_note` 提醒)。

---

## 尚未完成

- Windows:全域快捷鍵、OpenAPI 匯入、服務目錄、Skill 調適、系統通知
- Windows app 其他頁面(工具、記錄、自訂 / 複合工具、設定)的實機互動驗證(「下游」頁已驗過)
- 程式碼簽章(macOS notarization / Windows Authenticode)—— 兩者都要付費憑證
- Intel macOS 的預先打包版本
- OAuth client 預先註冊(無 DCR 服務的 client_id / secret 設定)
- 遠端存取的驗證設計(目前只綁本機)
- Hub 以 HTTP 對外(讓 client 貼一個 URL 就連,免 stdio)

---

## 回報問題

開 [Issue](https://github.com/juinwei7/MCP-Hub/issues)。附上這些會快很多:

| | |
|---|---|
| 平台與版本 | macOS 14 / Windows 11、app 的版本號 |
| app 崩潰 | macOS `~/Library/Logs/DiagnosticReports/`、Windows `%LOCALAPPDATA%\MCP Hub\crash.log` |
| 通知沒出現 | macOS `~/Library/Application Support/MCP Hub/notifier.log` |
| 下游連不上 | 「記錄」那頁的錯誤訊息 |

**不要附 `actions.db` 或 `.secret_key`** —— 前者含你的下游設定,後者是解開
裡面密鑰的金鑰。

這個專案是為了自己用而寫的,所以功能取捨會偏向作者的使用情境。
PR 歡迎,但開之前先開個 Issue 談一下方向比較不會白做。

---

## License

[MIT](LICENSE) © weiwei
