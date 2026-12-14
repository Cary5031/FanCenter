# 提案：status-web

- 類型：新功能
- 日期：2026-12-14

讓使用者從外部網站查看主機目前的狀態：溫度、風扇、功耗、電壓與趨勢。

## 為什麼做

- 使用者想在外面也能知道主機現在的狀況，並透過 Cloudflare Tunnel 連線。
- FanCenter 只有桌面介面；遠端桌面太重，也不適合手機。

## 設計

### 拆成兩個行程

- FanCenter 以最高權限執行、直接寫 EC／SMU，不能直接面對網際網路。
- 所以 FanCenter 只多一個**唯讀的本機 API**；登入、歷史、網頁都放在另一個**低權限的 Windows 服務** `FanCenter.Web`。
- 網頁服務被攻破也碰不到硬體；FanCenter 也不必載入 ASP.NET Core。

### 本機狀態 API（`FanCenter.App`）

- `HttpListener`，只綁 `http://127.0.0.1:<port>/`，預設 8765。
- 設定：`StatusApiEnabled`（預設關閉）、`StatusApiPort`；設定頁「一般」加一個勾選框與狀態文字。
- 路由：`/api/status`（JSON）、`/`（索引）。只接受 GET／HEAD，其他回 405。
- Host 標頭不是 `127.0.0.1:<port>` 或 `localhost:<port>` 就回 421（擋 DNS rebinding；http.sys 不會替明確 IP 的前置詞檢查 Host）。
- JSON 以快照、版面、設定三個物件的參考相等做快取，每個 tick 最多序列化一次。

### 狀態格式（`FanCenter.Core/Engine/StatusReport.cs`）

- `schema: 1`；camelCase、列舉用名稱；NaN／無限大轉成 null；第一個 tick 之前數值是 null。
- 內容：程式資訊、各裝置與感測器（含最低／最高）、風扇（模式、指令、實際轉速、需求、智慧控溫的各溫度條件與主導條件）、功耗上限與效能模式、警示、風扇同步、各硬體來源狀態。

### 網頁服務（`src/FanCenter.Web`）

- ASP.NET Core minimal API，`net9.0-windows`，以 Windows 服務執行（LocalService、服務 SID `NT SERVICE\FanCenterWeb`）。
- 只綁 127.0.0.1:8766；對外由 Cloudflare Tunnel 等反向代理轉入。
- 每 2 秒讀本機 API；狀態分成等待中、正常、啟動中、停滯、讀不到。
- **登入**：25 字元 Crockford Base32 存取金鑰（125 位元），第一次啟動自動產生；登入後發簽章 Cookie（HttpOnly、Secure、SameSite=Lax，30 天），簽章金鑰由存取金鑰導出，換金鑰就讓所有登入失效；程式可用 `Authorization: Bearer`。登入只收 JSON；失敗延遲 800 ms；同一來源 15 分鐘 10 次就鎖。連線來自本機時才採用 `CF-Connecting-IP`／`X-Forwarded-For`。
- 經由代理以 http 連入時 308 轉到 https；https 回應加 HSTS。
- 安全標頭：CSP（不允許行內腳本）、`X-Frame-Options: DENY`、`nosniff`、`no-referrer`；API 不快取；不送 `Server` 標頭。
- `/healthz` 不需登入，只回答狀態字串，不含數值。
- **歷史**：30 分鐘原始資料 + 24 小時每分鐘平均／最低／最高；重要序列每 30 分鐘與停止時存成 `history.json.gz`。
- **前端**：純 HTML／CSS／JS，不需要建置工具。外觀比照桌面程式總覽頁的 HUD（只有深色）：裝置卡的弧形溫度儀表（與 `ArcGauge` 相同幾何：240° 弧、臨界紅色區段、目標三角形、預測紫點）、旋轉的風扇（`FanSpinner` 扇葉，轉速 60 + RPM × 0.27 度／秒，讀不到 RPM 時用 % 換算；系統要求減少動態時不轉）、發光數據條、切角面板；右欄是智慧控溫、警示、功耗。結構只在硬體改變時重建，數值就地更新（弧線與光點滑動）。另有趨勢圖（10 分鐘～24 小時）、電壓與電流、所有感測器。圖表依 dataviz 規則：類別色固定順序（桌面程式色相、調到深色背景的亮度帶，經驗證器檢查）、一張圖一個軸、功耗上限用虛線參考線、線尾標名稱、十字線提示、方向鍵、每張圖可切換表格。手機可用。

### 安裝（`tools/install-web.ps1`）

- 複製程式、建立服務（延遲自動啟動、當掉自動重新啟動）、資料夾關閉繼承（只有 SYSTEM、Administrators、服務 SID 與安裝的使用者可讀）、註冊事件記錄來源、啟動後檢查 `/healthz`。
- 再次執行就是更新；`-Uninstall`（`-RemoveData`）移除。
- 從原始碼的發行資料夾或 Release 的 zip 都能安裝。

### 這次不做

- 從網頁改設定或控制風扇（刻意保持唯讀）
- 多使用者、帳號與權限
- 推播通知（警示仍只在本機系統匣）
- Cloudflare Access 等第二層驗證（可由使用者自行加上）

### 已確認（2026-12-14）

- 使用者要求依 FanCenter 專案編寫網頁服務，並透過 Cloudflare 連接。
- 使用者同意由 Claude 用 Chrome 在 Cloudflare 儀表板新增公開網址（網址自訂），之後要求 commit 並發佈 1.6.0 正式版。

## 影響範圍

- 新增
  - `src/FanCenter.Core/Engine/StatusReport.cs`
  - `src/FanCenter.App/Infrastructure/StatusApi.cs`
  - `src/FanCenter.Web/`（專案、`wwwroot`）
  - `tools/install-web.ps1`
  - `tests/FanCenter.Tests/StatusReportTests.cs`
- 修改
  - `src/FanCenter.Core/Config/AppConfig.cs`：`StatusApiEnabled`、`StatusApiPort`
  - `src/FanCenter.App/Infrastructure/AppHost.cs`：建立與套用狀態 API、版本字串
  - `src/FanCenter.App/ViewModels/SettingsViewModel.cs`、`Views/SettingsView.xaml`：設定頁勾選框與狀態
  - `FanCenter.sln`：加入 `FanCenter.Web`
  - `README.md`：〈狀態網頁〉、〈資料位置〉、〈專案結構〉、〈下載〉
- 不動：控制引擎的控制邏輯、硬體來源、命令列工具
