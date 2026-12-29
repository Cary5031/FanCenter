# AI 交接文件：FanCenter

給接手這個專案的 AI 代理與開發者。開始任何工作前，先讀完〈1. 必守規則〉。

- 最後更新：2026-12-29，對應 v1.10.0（`205863d`，UPS 監測與外接電源推算）
- 使用者使用繁體中文（台灣），回覆與文件都用繁體中文
- 指令用法、介面、資料位置、專案結構寫在 README，這裡不重複；這份文件記錄 README 沒有的東西：規則、決策、修改脈絡、硬體知識、實機驗證、部署現況與踩過的坑

**維護方式**：每次重要修改、實機測試或部署變動之後，更新〈3. 修改紀錄〉〈5. 實機驗證紀錄〉〈6. 開發機部署現況〉，以及上面的日期與版本。**這個儲存庫是公開的**：不要寫入私人 email、含使用者名稱的路徑、硬體序號或帳號資訊。

---

## 1. 必守規則

1. **寫入硬體前要使用者明確同意。**
   - 已驗證可以寫入的只有兩種：EC 主風扇與副風扇轉速表的轉速（duty）位元組；SMU 指令 0x14／0x15／0x16，範圍 15–75 W。
   - EC 的門檻溫度、0x2F、EC 指令 0xB1／0xB2 都沒有試過，不要寫。OEM 指令 0xB7／0xB6／0xBA／0xB9 試過無效。
   - SMU 的其他指令、或高於 75 W，都要先問。降低功耗上限的測試，執行前要先告知。
2. **風扇有沒有反應，只有使用者的耳朵能確認。** EC 沒有轉速計；記憶體溫度幾秒內就跟著負載變，溫度下降不能當證據。
3. **不要自己改使用者的設定**（風扇模式、功耗模式、設定檔）。唯一例外：過熱時切回自動。
4. **不要隨便停掉常駐的 FanCenter。** 需要更新或測試時，用 `FanCenter.exe --exit` 讓它正常結束（會先把 EC 轉速表寫回 BIOS 預設、還原功耗上限），做完立刻用排程重新啟動。
5. **不要開啟 LibreHardwareMonitor 的 Storage**（`IsStorageEnabled`）。它的磁碟列舉（DiskInfoToolkit）偶爾會讓整個行程當掉；儲存裝置改由 `NvmeStorageProvider` 用 Windows 唯讀 IOCTL 讀取。
6. **Git 身分**：commit 的作者與提交者一律用 GitHub 的 noreply 地址 `46435315+Cary5031@users.noreply.github.com`。開發機的 git 設定是私人 email，commit 時加 `-c user.email=<noreply>`，推送前用 `git log origin/main..HEAD --format='%ae %ce'` 檢查。
7. **只有使用者要求時才 commit／push。** 工作流程：功能分支 → 快轉 `main` → 改 `Directory.Build.props` 的版本 → tag → GitHub Release（附單一執行檔與 SHA-256）。使用者也會從其他電腦推送，動手前先 `git fetch`。
8. **.NET 9 的官方支援已在 2026-11-10 結束。** 改成 .NET 10 要先問使用者。

---

## 2. 專案概況

- Windows 風扇與功耗智慧控制：WPF 圖形介面（`FanCenter.App`）、核心程式庫（`FanCenter.Core`）、命令列工具（`FanCenter.Cli`）、狀態網頁服務（`FanCenter.Web`，v1.6.0 起）、xUnit 測試。.NET 9、x64。
- 儲存庫：<https://github.com/Cary5031/FanCenter>，2026-12-09 起公開，MIT 授權（第三方元件見 README〈授權〉）。
- 建置與測試：

  ```powershell
  dotnet build FanCenter.sln -c Release
  dotnet test FanCenter.sln -c Release
  dotnet publish src\FanCenter.App\FanCenter.App.csproj -c Release -p:PublishProfile=SingleFile   # → publish\win-x64\FanCenter.exe
  dotnet publish src\FanCenter.Web -c Release -o publish\web                                       # 狀態網頁（相依 ASP.NET Core Runtime）
  ```

- Release 的附件（v1.6.0 起）：`FanCenter.exe`，以及 `FanCenter.Web-<版本>.zip`（`publish\web` 的內容加上 `tools\install-web.ps1`，放在 zip 的根目錄；安裝腳本發現旁邊有 `FanCenter.Web.exe` 就直接用它所在的資料夾）。

- 執行檔的 ProductVersion 內含 commit，例如 `1.2.0+7ed8ad3…`，可以用來確認執行檔是從哪個 commit 建置的：`(Get-Item FanCenter.exe).VersionInfo.ProductVersion`。
- 驗收標準：Debug 與 Release 都是 0 個警告；全部測試通過（v1.2.0 是 125 個，v1.2.1 是 132 個，v1.3.0 是 182 個，v1.4.0 是 209 個，v1.5.0 是 241 個，v1.6.0 是 245 個，v1.6.1 是 252 個，v1.7.0 是 264 個，v1.8.0 是 338 個，v1.9.0 是 340 個，v1.9.1 是 393 個，v1.10.0 是 423 個）。
- **發佈前確認執行檔內含的 .NET 版本**：單一執行檔會內含「建置用的 SDK 所知道的最新 .NET 9 修補版」，SDK 太舊就會包進舊的執行環境。第二台測試機的 SDK 9.0.304 只知道 9.0.8，v1.4.0 是加上 `-p:RuntimeFrameworkVersion=9.0.23`（當時 NuGet 上最新的 9.0 修補版，和 v1.3.0 相同）重新發佈的。檢查方式：在執行檔裡搜尋 `runtimepack.Microsoft.NETCore.App.Runtime.win-x64/` 後面的版本。不要把版本寫死在發佈設定檔，否則以後會被釘在舊版。

---

## 3. 修改紀錄

| commit | 版本 | 內容 |
|---|---|---|
| `5fac63c` | | 初版：GPU 熱點／記憶體接面預測控溫、NVIDIA 功耗上限調節 |
| `6fd85fc` | | 單一執行檔內附 PawnIO 安裝程式 |
| `98bf3ac` | v1.0.0 | README 加上預先編譯執行檔的下載連結 |
| `c90d530` | v1.1.0 | 筆電雙風扇同步：CPU 或 GPU 過熱時兩個風扇以相同轉速運轉 |
| `b136fd0` | | 支援 Minisforum AI X1 Pro：EC 風扇、CPU 功耗上限（SMU）、記憶體溫度保護（細節見下） |
| `4d62d78` | | 加入 MIT 授權與 README〈授權〉第三方元件表 |
| `42b1407` | | 感測器：多張 NVIDIA 卡的顯示記憶體改用 NVML 逐卡讀取；新增電池、網路（只列實體網卡）、系統記憶體、ACPI 熱區；新增「傳輸速率」類型 |
| `7ed8ad3` | v1.2.0 | 版本 1.2.0：第一個包含 X1 Pro 支援的公開版本 |
| `865d508` | | 智慧控溫：熱點與核心模型的記憶體係數加上合理範圍，修正參數發散；前饋不再用記憶體負載的峰值（細節見下） |
| `b48c02b` | v1.2.1 | 版本 1.2.1：熱模型修正的發布版 |
| `8762999` | | Dell 桌機：透過 BIOS 的 DDV 介面讀取風扇轉速（唯讀，僅監控；細節見下） |
| `0d0a213` | | 儲存裝置：讀不到溫度的磁碟（SATA、USB 外接碟）也列出，只顯示使用狀況（細節見下） |
| `3fed04f` | v1.3.0 | 版本 1.3.0：Dell DDV 風扇與列出所有磁碟的發布版 |
| `2b61555` | | 感測器：NVIDIA 顯示卡各供電輸入（PCIe 插槽、8-pin）的功耗、電流與電壓，經 NVAPI 未公開查詢，只供顯示（細節見下） |
| `2f1a8b9` | v1.4.0 | 版本 1.4.0：顯示卡各供電輸入的發布版 |
| `3bfa774` | | README：更新過時的描述（儲存庫已公開、實機測試過的平台、各供電輸入、Dell 風扇、熱模型係數限制等） |
| `9f01e45` | | 顯示卡供電接頭監測：某一路 8-pin 的線材與接頭電阻變大時警示並跳出系統匣通知（細節見下） |
| `41d9c1a` | v1.5.0 | 版本 1.5.0：顯示卡供電接頭監測的發布版 |
| `8ef28fd` | | 接頭電阻監測：學會基準的記錄不再列出估計電阻（實測是負值，容易被誤會；細節見下） |
| `381ef2b` | | 狀態網頁：FanCenter 的本機狀態 API、狀態網頁 `FanCenter.Web`（Windows 服務）與安裝腳本，給 Cloudflare Tunnel 對外（細節見下） |
| `8ec8154` | | 安裝腳本：Windows PowerShell 5.1 也能執行 Release 的 zip（`$PSScriptRoot`、sc.exe 參數跳脫，見〈7.〉） |
| `07e219d` | | 狀態網頁改成與桌面程式相同的 HUD 外觀：弧形儀表、旋轉的風扇、發光數據條（細節見下） |
| `a145355` | | 狀態網頁：首頁引用的 app.js／app.css 加內容雜湊（Cloudflare 會把 .js／.css 的瀏覽器快取改成 4 小時，細節見下） |
| `5f64858` | v1.6.0 | 版本 1.6.0：狀態網頁的發布版 |
| `4f5fd1f` | | 智慧控溫：同一張顯示卡的風扇同步、模型依實測修正、接近目標時預測不往下拉（細節見下） |
| `c25a46e` | v1.6.1 | 版本 1.6.1：同卡風扇同步與模型修正的發布版 |
| `2249415` | | 總覽：顯示卡卡片加上顯示記憶體與共用記憶體用量（細節見下） |
| `e9f65a2` | v1.7.0 | 版本 1.7.0：顯示卡記憶體用量的發布版 |
| `073400d` | | 狀態網頁：從入口網站帶入加密的存取金鑰登入，預設不啟用（細節見下） |
| `2a44998` | v1.8.0 | 版本 1.8.0：從入口網站登入的發布版（`FanCenter.exe` 只有版本號不同） |
| `40c619c` | | 狀態網頁：可切換的視覺風格，加入「夜城」（細節見下） |
| `7ace078` | v1.9.0 | 版本 1.9.0：風格切換的發布版（`FanCenter.exe` 只有版本號不同） |
| `af099cf` | | 溫度控制總檢查：熱模型、模型修正、感測器遺失的保護（細節見下） |
| `80f062f` | v1.9.1 | 版本 1.9.1：溫度控制總檢查的發布版（狀態網頁服務只有版本號不同） |
| `edf687a` | | UPS 監測、外接電源與主機用電估算（細節見下） |
| `205863d` | v1.10.0 | 版本 1.10.0：UPS 監測與外接電源估算的發布版 |

### X1 Pro 支援（`b136fd0`）的內容與脈絡

- 使用者要求：讓 FanCenter 完整偵測、控制這台 AI X1 Pro；另外加上記憶體溫度偵測，因為記憶體過熱會降頻。
- 新增的硬體來源：
  - `Hardware/Minisforum/`：EC 風扇（`MinisforumEcProvider`、`X1ProEc`）、診斷（`X1ProDiagnostics`）、與 X1Pro-FanControl 協調（`X1ProFanControlPeer`）
  - `Hardware/Amd/`：Ryzen SMU（`RyzenSmu`、`RyzenSmuProvider`）、AMD 顯示驅動 ADL（`AdlPmLogProvider`）
  - `Hardware/PawnIO/`：PawnIO 模組載入（`PawnIoModule`，模組取自 LibreHardwareMonitorLib 內嵌的資源）、ACPI EC 交易（`AcpiEmbeddedController`）
  - `Hardware/Windows/NvmeStorageProvider`：取代 LHM Storage
- 引擎：風扇可以宣告冷卻對象（`CoolingRoles`）與安全轉速（`FailsafePercent`）；自動模式下仍守記憶體的溫度極限；CPU 的智慧功耗調節以「負責 CPU 的風扇」為準（X1 Pro 是主機板 EC 的主風扇）。
- 實機測試後補上的修正：EC 交易逾時重試、判定「被別的程式改掉」前先重讀、簽章改成每 60 秒檢查一次（原因見〈4. EC 與作業系統的競爭〉）。
- 介面：沒有轉速計的風扇只顯示百分比；智慧功耗調節的說明依實際可調的裝置顯示；總覽加上「記憶體・儲存」卡，趨勢圖加上記憶體。
- 命令列：`x1pro-dump`（唯讀）。設定頁加上 Minisforum EC 與 Ryzen SMU 控制開關。
- **合併 v1.1.0 時的注意事項**：這個 commit 原本建立在 v1.0.0 上，推送前改接到 v1.1.0 後面，只有 README 衝突。雙風扇同步只會把 `DeviceKind.Laptop` 的風扇分成一組，X1 Pro 的 EC 是 `DeviceKind.Motherboard`，所以不受影響。`ControlFan` 裡兩個安全轉速分支也照新版慣例設定了 `own`（自身需求）。

### 熱模型修正（`865d508`）的內容與脈絡

- 使用者回報：RTX 3090（第二台測試機，見〈6.〉）在智慧模式、效能設定檔下，溫度還沒到目標，風扇卻是 100%。
- 原因：
  - 熱點模型把熱歸給記憶體負載：學到 γ=8、θ=[63.8, 343.7, 14.7]，記憶體係數是功耗係數的 5 倍。前饋又用記憶體負載的峰值保持（20 秒），所以 AI 推論時記憶體負載一高，就推算出 125%。
  - 核心模型沿著記憶體係數的下限（−1.5 倍功耗係數）發散，θ 約 1.5×10⁹，偏差卡在 −15。因為可信度是 0，實際用的是先驗，沒有影響轉速，但模型已經壞了。
  - 發散的起因：長時間閒置時記憶體負載是 0，記憶體係數沒有激勵，遺忘因子讓它的共變異數一路累積。負載一來參數就大幅跳動，再被逐軸夾值，於是沿著邊界一起漂走。
- 修正：
  - `ThermalPrior.MemoryCeilingRatio`：熱點與核心的記憶體係數上限是 0.25 倍功耗係數。顯示記憶體接面不設上限，因為記憶體負載確實會讓它變熱。
  - `RecursiveLeastSquares.Constrain`：在 RLS 的度量下投影（沿最不確定的方向修正，P 不變），取代逐軸夾值。
  - `SteadyStateModel`：每次更新後檢查，數值非有限或功耗係數超過先驗 20 倍，就把那個候選重設回先驗（`Resets` 計數）。`Import` 會捨棄不合理或超出範圍的候選，全部不合理就重新學習。
  - `SmartFanController.FeedforwardLoad`：只有記憶體係數為正的模型（顯示記憶體）用峰值保持，熱點與核心改用即時值。
- 測試：`ThermalModelBoundsTests`。「長時間閒置、穿插推論負載」的情境在舊版程式碼上會重現兩個問題：核心模型的一個候選發散到 4.6×10⁹；熱點模型 γ=8 學出的記憶體係數和功耗係數差不多大。
- **不是 bug 的情況**：效能設定檔的熱點目標是 83 °C，3090 在 320–350 W 時，風扇 100% 是真的需要，智慧功耗也會把上限降到 321 W 左右。

### Dell DDV 風扇與列出所有磁碟（`8762999`、`0d0a213`）的內容與脈絡

- 使用者要求：第三台測試機（Dell OptiPlex Micro 7010，見〈6.〉）偵測不到風扇；之後要求 SSD 全部列出，讀得到溫度就顯示，讀不到就只列出裝置。
- 偵測不到風扇的原因：這台沒有 Super I/O。LHM 在 LPC 0x2E 讀到晶片 ID 0xFE00（Unknown ITE/SMSC），所以沒有主機板感測器；PawnIO 正常，CPU 溫度讀得到。
- 風扇轉速只能從 Dell BIOS 的 DDV（Dell Diagnostic Values）讀：`root\WMI` 的 `DDVWmiMethodFunction`，介面版本 3，資料格式與 Linux 的 `dell-wmi-ddv` 驅動相同。`Hardware/Dell/`（`DellDdvWmi`、`DellDdvProvider`）只讀不寫，風扇顯示為「僅監控」。
- 控制的可能性（只讀 ACPI 表研究，沒有呼叫任何方法）：
  - BIOS 屬性 `FanCtrlOvrd`（`root\dcim\sysman\biosattributes`）只能切換全速。
  - `root\dcim\sysman\ecinterface`（ACPI 裝置 WMEC）沒有公開文件：`OpaqueAccess.VarCmd` 是不過濾的 EC 指令通道；`FixedCmd` 在這版 BIOS 是空殼；`DTTOemFn` 讀寫 Intel DTT 的 OEM 變數。
  - `root\dcim\sysman\diagnostics` 的 `LegacyDiags.Execute` 是 Dell SMM over WMI（Linux `dell-smm-hwmon` 6.8 起支援）。OptiPlex 7010 不在 Linux 的手動控制允許清單；關閉 BIOS 風扇控制的指令 0x30A3／0x31A3 被標示為有風險。
  - **使用者決定 Dell 風扇維持僅監控。** 使用者沒有要求就不要再提議控制，也不要呼叫上述任何方法，只讀的也不要（SMM 呼叫可能讓系統卡住）。
- 讀不到的溫度是硬體限制，不是 bug：
  - 兩條 DDR4 SODIMM 沒有溫度感測器（SPD 沒有標示，也偵測不到 TSOD）。DDV 有一個「Memory」熱感測器（推測在主機板上），沒有接進 FanCenter。
  - PLEXTOR PX-256M6Pro（SATA）：沒有 SMART 190／194，SCT 狀態無效，Windows 的溫度屬性失敗（錯誤 1117）。
  - USB 外接盒（Realtek RTL9210B-CG 橋接晶片）：Windows 的溫度屬性與 ATA 協定查詢都失敗（錯誤 1117），要讀得用橋接晶片的專屬指令。
- `NvmeStorageProvider`：匯流排加上 USB（7）。讀不到溫度的磁碟也列出，只建立使用率、讀寫速度與已用空間，不建立溫度感測器與門檻，之後也不再查詢溫度、不累計「連續讀不到溫度」；狀態文字標示「讀不到溫度」。總覽的 SSD 溫度錶與「SSD 讀寫」、風扇的 SSD 條件與警示都依溫度角色篩選，所以只看有溫度的磁碟，介面程式碼沒有改。
- 磁碟只在啟動時偵測，執行中插拔 USB 外接碟要重新啟動 FanCenter（已寫進 README〈已知限制〉）。
- 測試：`DellDdvTests`、`StorageListingTests`。提案與驗收條件在 `sdd/archive/2026-12-10-add-dell-ddv-fan/`、`sdd/archive/2026-12-10-list-all-disks/`。

### 顯示卡各供電輸入（`2b61555`）的內容與脈絡

- 使用者要求：第二台測試機的 RTX 3090 想看 PCIe 插槽與兩個 8-pin 各吃多少電。
- 為什麼用未公開介面：NVML 只有板卡總功耗；LHM 0.9.6 只有占 TDP 的百分比（電源拓撲只有 GPU、Board 兩項）；LHM 的「Power Monitor」只支援外接的 WireView Pro II；NVIDIA 開發者論壇上同樣的問題沒有答案。
- 做法來自 LHM 未合併的 PR #2594：`NvAPI_GPU_ClientOcInfoGetStatus`（0x67F31384）讀項目定義，`NvAPI_GPU_ClientOcMeasurementGetStatus`（0x31B7A4CD）讀即時量測。PR 有兩種資料格式；這張卡（驅動 32.0.16.2147）接受較舊的那種（mode 0）。
- 紀錄的欄位（位元組位置）：項目定義是 0 類型、4 通道、8 單位、12 最低、16 預設、20 最高上限；量測是 0 類型、8 數值（mW 或 mA）。
- 這張卡的項目（**編號每張卡不同**，PR 在 RTX 5090 上的編號就不一樣，所以不能寫死）：
  - 2：板卡總功耗，100／350／400 W，和 NVML 一致
  - 5、6、7：通道 4、5、6 的輸入功耗（類型 3），上限 66／78 W、150／175 W、150／175 W，依序是 PCIe 插槽、8-pin #1、8-pin #2
  - 8、9、10：同樣三個通道的電流（類型 4、單位 1）
  - 其他項目（類型 13、14，以及類型 4 但單位是功耗的 16、17）意義不確定，沒有使用
- 這張是原廠版（`SUBSYS_147D10DE`），卡上其實是 12-pin 接頭；驅動把它分成兩路，對應轉接線上的兩個 8-pin。
- 判斷與保護（`GpuPowerRails`）：
  - 只採用上限有效的項目；依通道把功耗和電流配對；依預設上限判斷接頭（66 W 以下是 PCIe 插槽、75 W 是 6-pin、150 W 是 8-pin、300 W 以上是 16-pin）。
  - 啟動時讀一次，各路加總和板卡總功耗相差 10%（至少容許 5 W）以內才建立感測器。這張卡實測三路加總和總功耗完全相同。
  - 電壓由功耗除以電流推算（約 12.26 V）。
- 接到 `NvmlProvider`：依 PCI 匯流排編號對應 NVAPI 的 GPU；啟動時處於 D3 的卡不探測；輪詢沿用 `GpuWakeGuard`。感測器來源標示「NVIDIA NVAPI」，設定頁狀態加上「N 張可讀各供電輸入」，啟動時記錄讀到的各路功耗；沒有可判斷的輸入時記一行 Info（例如 RTX 4070 Laptop）。
- 一次量測查詢約 5 ms（緩衝區 721 KB），每個週期讀。
- 沒有用 I2C 直接讀卡上的 INA3221：要經 `NvAPI_I2CReadEx` 對晶片寫暫存器位址，風險比較高，這次不需要。
- 測試：`GpuPowerRailsTests`（用這張卡的實測資料）。提案與驗收條件在 `sdd/archive/2026-12-10-gpu-power-rails/`。

### 顯示卡供電接頭監測（`9f01e45`）的內容與脈絡

- 使用者先問顯示卡的電源接頭有沒有溫度感測器：沒有。RTX 3090 FE 只回報核心、熱點、顯示記憶體接面三個溫度。LHM 0.9.6 支援外接的 Thermal Grizzly WireView Pro II（接頭溫度、每根針腳的電流；要開 `IsPowerMonitorEnabled`，FanCenter 沒開）。使用者選擇在 FanCenter 加上「某一路 8-pin 電阻變大」的警示。
- 實機量測（10 Hz 唯讀取樣 60 秒，閒置約 105 W）：驅動每 100 ms 更新；推算電壓（功耗 ÷ 電流）每筆雜訊 1.2–2.5 mV；三路電流高度相關（0.82–0.92），只用閒置資料解出的電阻不穩定（16.6／38.7／14.6 mΩ），所以一定要有高負載資料才學得會。
- 做法（細節見 `RailResistanceMonitor` 的類別註解與 `sdd/archive/2026-12-10-rail-resistance-alert/proposal.md`）：
  - 模型 `V_j = U + c_j − R_j·I_j`，每筆各路減去平均消掉電源電壓 `U`；累積正規方程式，每一路 8-pin 的低負載（< 40% 額定）與高負載（≥ 60% 額定）各 180 筆、總共 600 筆才解；脊迴歸先驗每路 8 ± 10 mΩ 固定分不清的方向；模型誤差 > 10 mV 不採用。學會後固定不變。
  - 比對：預測各路電壓，量到的比預測低多少就是多出來的壓降；每一路和「多出來的壓降最小的另一路」比較，換算成電阻變化，最近 120 筆取中位數。**最早用「其他各路的平均」當參考**，200 組亂數種子的模擬發現兩個問題：沒問題的那一路顯示負值、兩條線材一起變差只量到一半（+5 mΩ 只量到 2.6 mΩ，低於注意門檻），所以改掉。
  - 門檻是暫定的物理估算：以額定電流多發熱 0.5 W 為「注意」、1.5 W 為「警告」（8-pin 約 3.2／9.6 mΩ），壓降至少 15 mV，降級要低於門檻的 80%。
- 存檔 `power-rails.json`：鍵是 GPU UUID 的 SHA-256 前 16 字元（儲存庫是公開的，不把序號寫進檔案或記錄）。學習中每 5 分鐘、學會時、結束時存。**命令列只讀不寫**，避免蓋掉常駐版的累積量。
- 通知：`EngineAlert` 加上 `Notify`；App 的 `NotifyAlerts` 在警示新出現或升級時呼叫 `TrayIcon.ShowAlert`。provider 警示保留 300 秒，回到正常 5 分鐘後才會消失，再出現時會再通知。
- 只讀取，不寫入任何硬體設定，也不自動調低功耗上限。
- 調整門檻的資料：記錄檔在每次高負載結束（持續高負載時每 6 小時）寫「高負載 N 分鐘，接頭電阻變化：…」。
- 實機高負載（使用者的 AI 運算，板卡約 180–350 W）：
  - 運算開始約 3 分鐘後學會基準，模型誤差 2.4 mV；之後 8 分鐘的摘要是 8-pin #1 +0.1 mΩ、8-pin #2 +0.5 mΩ，沒有警告。
  - 負載分配大致固定（PCIe 插槽約 17–19%、兩個 8-pin 各約 40%），所以個別電阻的絕對值解不出來，解出 −1.6／−2.1／+1.3 mΩ。記錄檔原本列出這些值，`8ef28fd` 改成只寫模型誤差。
  - 負載時三路電壓一起從約 12.27 V 降到約 12.1 V（電源端的共同壓降，減去平均後消掉）。
- 測試：`RailResistanceMonitorTests`（模擬的電源與線材，含兩個 8-pin 並聯時分流跟著電阻改變）。

### 狀態網頁（`381ef2b`、`07e219d`、`a145355`，v1.6.0）的內容與脈絡

使用者想從外部網站查看主機目前的狀態（2026-12-14）。用法寫在 README〈狀態網頁〉，這裡記錄設計決策：

- **拆成兩個行程。** FanCenter 以最高權限執行、直接碰 EC／SMU，不適合直接面對網際網路。所以 FanCenter 只多一個唯讀的本機 API（`StatusApi`），對外的登入、歷史與網頁都在另一個低權限的 Windows 服務 `FanCenter.Web`（LocalService、服務 SID `NT SERVICE\FanCenterWeb`）。網頁服務被攻破也碰不到硬體，FanCenter 也不必載入 ASP.NET Core。
- **本機 API**（`src/FanCenter.App/Infrastructure/StatusApi.cs`）：`HttpListener` 綁 `http://127.0.0.1:<port>/`，設定 `StatusApiEnabled`（預設關閉）、`StatusApiPort`（8765）。只接受 GET／HEAD。**http.sys 不會替明確 IP 的前置詞檢查 Host 標頭**（實測 `Host: evil.example:8765` 一樣回 200），所以程式自己檢查，不是 `127.0.0.1:<port>`／`localhost:<port>` 就回 421，用來擋 DNS rebinding。JSON 以快照、版面、設定三個物件的參考相等做快取，每個 tick 最多序列化一次。設定變更在執行緒集區呼叫 `Refresh()`，在鎖裡讀最新的 `Engine.Config`，順序不會亂。
- **狀態格式**（`src/FanCenter.Core/Engine/StatusReport.cs`）：`schema: 1`，camelCase、列舉用名稱；NaN／無限大轉成 null；第一個 tick 之前數值都是 null。之後改格式要遞增 `CurrentSchema`，網頁端看 `schema` 判斷。
- **網頁服務**（`src/FanCenter.Web/`，ASP.NET Core minimal API，`net9.0-windows`）：只綁 127.0.0.1:8766，對外靠 Cloudflare Tunnel。每 2 秒讀一次本機 API；`sequence` 沒變就不記歷史。存取金鑰是 25 字元 Crockford Base32（125 位元），第一次啟動自動產生在 `%ProgramData%\FanCenter\Web\access-key.txt`；Cookie 是 `{到期時間}.{HMAC}`，簽章金鑰由存取金鑰導出，換金鑰就讓所有登入失效，所以不需要伺服器端的工作階段表。登入只收 JSON（擋表單 CSRF），失敗延遲 800 ms，同一來源 15 分鐘 10 次就鎖；來源只有在連線來自本機（cloudflared）時才採用 `CF-Connecting-IP`。
- **前端**（`wwwroot`，純 HTML／CSS／JS，不需要建置工具，CSP 不允許行內腳本）：使用者要求外觀與桌面程式一樣「絢麗」，所以照搬總覽頁的 HUD（只有深色）：`Colors.xaml` 的色票、`ArcGauge` 的幾何（起點 150°、掃 240°、20–110 °C、臨界紅色區段、目標三角形、預測紫點、中央數值／標籤／「目標 · 預測」或「峰值」）、`FanSpinner` 的扇葉（轉速 60 + RPM × 0.27 度／秒；讀不到 RPM 時以 % × 40 當 RPM；`prefers-reduced-motion` 時不轉）、`GlowBar`、`HudFrame` 的切角與角括號（CSS `clip-path`）。儀表與風扇用 SVG，結構只在硬體改變時重建、數值就地更新，弧線與光點才有 CSS 滑動動畫；扇葉用 `requestAnimationFrame` 轉，改速度不會跳。目標／預測／臨界取自智慧控溫的溫度條件（依 `sensorId` 對應），沒有就用各角色的預設臨界溫度。版面：左欄 GPU 卡、CPU 卡＋風扇、記憶體・儲存卡、趨勢；右欄智慧控溫、警示、功耗；窄螢幕改單欄（CSS `order`）；卡片內用 container query 決定儀表與數據條並排或上下排。圖表依 dataviz 規則：類別色 6 個（桌面程式色相調到深色背景的亮度帶：`#0CAFC3 #D18B00 #E464C1 #78AF05 #9F83FF #E97737`，驗證器全部通過；原本的霓虹色亮度帶不合格）、一張圖一個軸（溫度、轉速 %、功耗 W、負載 % 分開畫，不學桌面程式的雙軸）、功耗上限用虛線參考線、線尾標名稱、十字線提示、方向鍵、每張圖可切換表格。狀態色只用在狀態，並附圖示與文字。
- **快取**：伺服器對靜態檔送 `no-cache`，但 **Cloudflare 會把 .js／.css 的瀏覽器快取改成 `max-age=14400`**（HTML 不會），更新後瀏覽器可能拿新 HTML 配舊腳本而整頁壞掉。所以首頁由 `IndexPage` 提供：啟動時讀 `index.html`，把 `app.js`／`app.css` 改成 `?v=<內容 SHA-256 前 12 碼>`。新增其他會改的靜態檔時，記得加進 `IndexPage.Assets`。
- **歷史**：30 分鐘的原始資料 + 24 小時的每分鐘平均／最低／最高；溫度角色、電壓、風扇、功耗這些重要序列每 30 分鐘與停止時存成 `history.json.gz`。
- 測試：`StatusReportTests`（4 個）。網頁服務當時沒有單元測試，用實機與無頭 Edge 驗證（見〈5.〉〈7.〉）；入口網站登入起有 `HandoffTests`。

### 同卡風扇同步與模型修正（`4f5fd1f`，v1.6.1）的內容與脈絡

提案、模擬數據與排除的做法寫在 `sdd/archive/2026-12-19-gpu-fan-sync-model-correction/`，這裡只記重點。

- **使用者問題（2026-12-19）**：「現在溫度很高，不是應該要全速運轉了嗎？」
  - 環境：開發機外接 RTX 3090，見〈6.〉。目標溫度是使用者自己調高的（熱點 90°C），並明確要求維持。
  - 智慧控溫本來就是把溫度控制在目標，不是「熱就全速」。這點要先跟使用者說清楚，不能動目標。
- **三個原因**：
  1. **學到的熱點模型太樂觀，可信度卻是 1.00。**
     - 230 W、兩個風扇 30% 時，模型預測穩態 76–80°C，實際超過 92°C。
     - 一次負載開始後，熱點 54→92°C，兩個風扇停在 30%，約 95°C 才加速；之後 94–97°C 約 6 分鐘。
     - 當時推測的原因：LLM 推論的功耗一陣一陣的，過不了準穩態偵測，模型幾乎只從閒置學。2026-12-23 找到更可能的機制：閒置讓模型忘記高負載，見下面的「溫度控制總檢查」。
  2. **同一張卡的兩個風扇各有各的模型與積分。**
     - 338 W、熱點 90°C 時，風扇 1 在 92–100%，風扇 2 只有 48–62%。
     - 原本的同步只處理 `DeviceKind.Laptop`。
     - 功耗調節要「全部智慧控溫風扇都飽和」才動作，所以也被風扇 2 卡住。
  3. 接近目標時，模型「等一下就會降溫」的預測把需求往下拉。
- **修正**：
  - **`ControlEngine.UpdateSameCardSync`**：同一張顯示卡的智慧控溫風扇，互相以對方上一週期「自己的需求」當最低轉速。
    - 沿用筆電同步的 `SyncFloor`／`FollowDuty` 機制，但不設 `SyncActive`、不產生 `FanSyncState`。`FanRuntime.SyncLabel` 只用在狀態文字。
    - 跟隨到上限算飽和（`followingAtMax`）。「風扇已達上限仍高於目標」的提醒只由不在跟隨的風扇發出。
  - **`SmartFanController.UpdateCorrection`**：計算模型修正量 `Correction`，用在穩態、前饋、預測權重與回報的可信度。
    - 只在溫度高過「模型穩態＋修正」而且持續上升時增加，所以準確的模型不會被修正。
    - **`FanLag` 是關鍵**：沒有它時，風扇一加速，模型穩態馬上變低，溫度卻還沒降，這段落差會被當成「模型太樂觀」，形成正回饋。模擬中修正從 12°C 一路跑到 19°C。
    - 用平滑的參考轉速也不行：模型準確時仍有約 3°C 的假修正。
    - 修正量只在記憶體中，不寫進 `models.json`。
  - **`NoPullBand`**：溫度在目標 2°C 以內、而且沒有在下降時，預測不低於目前溫度。
- **代價**：突發負載時風扇的變動量比 v1.6.0 多。模擬的穩定負載約 250，原本 120–150；LLM 約 1000，原本 620–770。
- **測試**：
  - `ModelCorrectionTests`（5 個）
  - `EngineTests.FansOnTheSameGraphicsCardRunTogether`
  - `OptimisticModelRegressionTests`：外接卡的熱模型、LLM 突發負載、合成的樂觀模型。這個測試在 v1.6.0 上失敗：熱點 97.1°C、230 秒超過 92°C、兩個風扇平均相差 9.5%。
- **怎麼用實機的模型重現**：見〈7.〉。

### 溫度控制總檢查（`af099cf`，v1.9.1）的內容與脈絡

- **使用者要求（2026-12-23）**：「請再詳細檢視程式，如溫度控制上有問題就修正」。目標溫度與使用者設定都沒有動。
- 過程：自己讀程式＋實機資料重播，另外做了四輪獨立審查（原本的控制律、第一版修正的引擎安全、完整修正的模型／控制器／感測器、最後一批修改）。下面每一項都先在實際程式上重現、寫成會失敗的測試再修。

**熱模型（`RecursiveLeastSquares`、`SteadyStateModel`）**

1. **閒置讓模型忘記高負載時學到的東西，可信度卻還是 1.00。** v1.6.1 那次事件很可能就是這個原因（症狀相同，但當時的模型檔沒有重播驗證）。
   - RLS 的遺忘因子（0.995）讓所有參數一起忘記。閒置時每 12.5 秒一筆，約 1000 筆（三個多小時）後高負載的資訊只剩千分之七，參數由雜訊決定。
   - 四個 γ 候選以最近幾筆的誤差挑選，閒置時大家都一樣準，等於由雜訊決定。實機 `models.json`：330 W、60% 的熱點預測在 18:59 是 82°C，19:51 是 100°C；兩個風扇的記憶體模型是 122°C 與 89°C。
   - 從來沒有資料的參數（CPU 的記憶體負載係數）讓共變異數頂到上限，等比例縮小又抵銷其他參數的遺忘，功耗係數就學不動了。
   - 修正：`ForgetAlong`（方向性遺忘，只忘掉這筆資料正在更新的方向）、`SelectionSpread`（候選預測相差不到 0.3°C 的資料不列入評比，存成 `Score`）、`AnchorTo`（讀入舊檔時，比先驗還不確定的係數退回先驗，閒置點不變）、`PreferConservativeCandidate`（舊檔沒有 `Score`，誤差差不多的候選選高負載時預測最熱的）。λ 試過 0.97–0.99，差別很小，維持 0.995。
   - 模擬（外接卡，學好後閒置 24 小時再跑 LLM，8 個 seed 平均）：熱點最高 97.3 → 92.5°C，超過 92°C 114 → 7 秒。
2. **可信度低時改採先驗，先驗卻錯得更多。** 重播實機 CPU 資料（12 筆準穩態樣本）：學到的模型均方根誤差 7.6°C，先驗 28.9°C。
   - 修正：先驗也在同一批資料上評分（`PriorMse`），混合比重改用 `LearnedShare`（依兩者的均方誤差分配，不低於可信度）。溫度預測的權重與介面顯示仍用 `Confidence`。
   - 重播 19:49–20:19 的實機資料：修正頂到上限的時間 926 → 58 秒。
3. **所需轉速跨過全速時跳一階**（1.00 → 1.25）：修正量或功耗稍微變動，需求就掉 26%，穩定負載下熱點衝到 93.6°C。改成沿同一條公式往上延伸，最多 1.25。

**控制器（`SmartFanController`）**

4. **功耗下降或剛啟動時，把熱慣性當成模型錯誤**：模型完全準確，350 → 250 W 仍多出 10.8°C 修正；啟動時第一筆功耗剛好偏低，多出 10.4°C。
   - 修正：比較的基準改成「目前的穩態（10 秒平滑，含 `FanLag`）」與「模型預期的溫度走勢（`ReferenceSlow`，依熱時間常數平滑）」取較高者。功耗升高仍直接反映。推論那種幾秒一變的負載，兩者平均相同，所以真的低估時照樣抓得到（模擬中最高溫與 v1.9.0 相差 0.4°C 以內）。
   - 代價：少了假修正帶來的額外轉速，負載每幾分鐘大幅變動時，超過 92°C 的時間有些情境略增（例如記憶體 38 → 57 秒，最高溫差 0.4°C）。
5. **過時的修正或積分讓風扇一直吵**：溫度停在目標十幾度以下時，修正不減少、積分也不往下收。CPU 單核心滿載換成分散負載後，風扇停在 41–49%，其實約 10% 就夠。前饋還在推高轉速時修正也能減少；積分是正的時候照常往下收。
6. **控制中斷後沿用舊的溫度紀錄**（切換模式、寫入失敗後暫停、睡眠）：恢復時把前後溫差當成幾秒內暴升，5–10 秒內誤判過熱。`Restart()` 清掉所有依時間累積的訊號，修正量保留；`Tick` 間隔超過 20 秒也會呼叫。
7. **功耗資料消失時前饋歸零、積分被清掉**：需求 58 → 30 → 80%。改由積分吸收差額。
   - 例外：開始控制的第一個週期還沒有功耗時，積分只是拿目前轉速猜的，30 秒內補上功耗就重新決定初值（`StartedWithoutPower`）。用猜的積分抵銷前饋，熱點會多衝 6°C。

**感測器遺失（`LhmProvider`、`Sensor`、`ControlEngine`、`PowerGovernor`）**

8. **讀取失敗看起來像新資料**：LHM 讀取失敗時保留上一次的值，`LhmProvider` 每個週期又把它蓋上新的時間，所以任何「讀不到」的保護在實機上都不會觸發。現在過熱保護用的溫度（有 `HardLimit` 的角色）在讀取前先清空（`ClearProtective`，用反射呼叫 LHM 內部類別的 setter），沒讀到就保留舊值與舊時間、5 秒後過期。實機唯讀驗證：149 個週期、6 個感測器都沒有漏讀。
9. **漏讀一次就放開風扇**：`SetValue(null)` 立刻變成「沒有資料」。`Sensor.LastValid` 讓控制沿用最後的值到新鮮時限（5 秒）。
10. **部分溫度遺失時，那個條件默默消失**：`TrackLostProtection`／`MissingProtection`。
    - 副風扇至少維持 `FailsafePercent`；顯示卡有負載（板卡功耗 ≥ 預設上限的 35%）時至少 70%。
    - **讀不到的條件維持它自己最後一次需要的轉速（`RememberNeeds`／`NeedOf`）**：滿載時風扇可能正是為了讀不到的那個溫度才全速，記憶體模組也可能已經到 75°C 極限。只有固定下限時，熱點會從 97 升到 105°C。讀到新值就更新，已到臨界或極限的以全速計。
    - **不要改成記「風扇當時的轉速」**：審查時的中間版本就是這樣，別的溫度剛好讓風扇全速時會一直卡在全速，先後遺失兩個溫度時又太低。
    - 剩下的弱點：負載剛開始幾秒就遺失時，那個溫度還沒算出高需求，只有 70%（模擬中最重的負載熱點到 104.6°C，v1.9.0 是 108.3°C）。要更好可以用模型依功耗估計需要的轉速。
    - NVAPI 的熱點與記憶體接面來自同一次讀取，會一起消失。閒置中消失、之後才跑 LLM：舊版熱點到 106°C，現在約 96–99°C。
    - **不要改成「交還驅動程式」**：第一版這樣做，審查發現剩下的溫度往往保護得更好（記憶體接面 91 → 106°C），還會讓臨界保護、功耗調節與學習都失準。
    - 熱點還在時少了核心不算遺失；整張卡都沒有資料是休眠；從來沒讀到過的不算（拔掉的模組），但一個記憶體模組都沒偵測到，或同一張顯示卡有核心溫度、設定裡的熱點／記憶體接面卻沒出現時，60 秒後就當作遺失（LHM 只在啟動時判斷一次）。
    - 累計缺 10 秒（加上 5 秒新鮮時限）才算遺失，連續正常 30 秒才解除。警示的 key 是 `sensor-lost:<風扇>`。
    - 功耗調節：原本有資料的溫度讀不到時，不恢復功耗上限。降載期間風扇固定在上限的規則，在顯示卡沒有負載時不套用（`IsPowerThrottled`），閒置時才不會一直吵。
- `models.json` 多了 `Score`、`PriorMse`，都可以省略；舊版讀得懂新檔，可以還原。檔案裡有 null 等損毀的項目時，改成重新學習（舊版那個風扇每個週期都會失敗）。
- **查過、不必改的**：主風扇的指令是保底值，控制器已經用 `EffectivePercent` 取 EC 的實際轉速。
- **審查認為可接受、沒有改的**：記憶體接面在 20 秒開／20 秒關的負載、散熱又比預設的時間常數快兩倍以上、模型又明顯低估時，最高溫會比 v1.9.0 高 3–7°C（不超過 95°C，臨界 106°C）。要改的話，縮短 `ReferenceSlow` 在記憶體接面的時間常數（目前 120 秒），並確認假修正沒有回來。
- **測試**：`LongIdleTests`、`PriorFallbackTests`、`DamagedModelFileTests`、`ControlTransientTests`、`SensorLossTests`（含真正的 LHM 記憶體類別接在軟體 SMBus 上）、`MemoryProtectionTests.AuxFanKeepsTheSafeSpeedWhenOnlyTheMemoryTemperaturesGoSilent`、`EngineTests.SleepingGpuDoesNotReleaseTheLaptopFans`。

### 顯示卡記憶體用量（`2249415`，v1.7.0）的內容與脈絡

提案、資料來源與排除的做法寫在 `sdd/archive/2026-12-22-gpu-memory-usage/`，這裡只記重點。

- **使用者要求（2026-12-22）**：總覽的顯示卡資訊加上 VRAM 使用量，AMD 內顯的記憶體也要顯示。
- **做法**：新增 4 個只供顯示的角色 `GpuMemoryUsed`、`GpuMemoryTotal`、`GpuSharedMemoryUsed`、`GpuSharedMemoryTotal`，桌面程式與狀態網頁的顯示卡卡片各加「顯示記憶體」「共用記憶體」兩列。
- **一張卡每個角色只能有一個來源**：狀態 API 沒有角色優先序，網頁的 `by(role)` 取第一個符合的感測器。
  - 專用記憶體：NVIDIA 用 NVML（LHM 的「GPU Memory …」本來就排除了），AMD／Intel 用 LHM 的驅動讀數「GPU Memory Used／Total」。
  - D3D 的專用記憶體不給角色。之後若要加其他來源，也要維持「一個角色一個感測器」，`StatusReportTests.GpuReportsMemoryUsageOncePerRole` 會檢查模擬器的部分。
  - 共用記憶體只有 D3D 統計；NVIDIA 卡沒有 D3D 的上限，所以那一列不畫橫條。
- **內建顯示晶片**：「GPU Memory Total」是 BIOS 劃出的 UMA 區（開發機的 890M 是 4 GB），D3D 的專用總量少一點（3.8 GB，工作管理員顯示的是這個）。共用記憶體上限是 73 GB，不是系統記憶體的一半。
- **開發機的實際數值**：3090 載著 LLM（閒置中）時顯示記憶體 23.3 / 24 GB（97%）、共用記憶體約 29 GB；890M 閒置時 0.8 / 4 GB。

### 從入口網站登入（`073400d`，v1.8.0）的內容與脈絡

協定、做法與排除的方案寫在 `sdd/archive/2026-12-22-web-handoff-login/`，用法寫在 README〈從入口網站登入〉，這裡只記重點。

- **來源**：使用者的入口網站由另一個 AI 對話維護，協定（v1）由那邊制定、各服務共用。改協定要先和那邊協調；換私鑰（`kid` 改變）時，入口網站會停止帶入，等管理者重新核對。
- **儲存庫是公開的**：入口網站的網址、端點路徑、info 字串都在開發機的 `settings.json`，不要寫進程式、測試或文件。測試用 `portal.example`。
- **Windows 的 X25519（CNG）**：匯入私鑰時不附公鑰，CNG 會自己算，但只接受已 clamp 的私鑰，否則是「不支援要求的操作」。匯入不在曲線上的公鑰丟 `PlatformNotSupportedException`，不是 `CryptographicException`，所以 `HandoffVerifier` 接住所有例外。
- **測試的加密端和解密端共用金鑰排程**，單靠它們互測抓不到排程寫錯；`AcceptsTokenFromIndependentHpkeImplementation` 的固定向量來自 Python `cryptography` 50.0.1，不要刪。
- 測試專案從這次起參考 `FanCenter.Web`（以前網頁服務沒有單元測試）。

### 狀態網頁的風格切換（`40c619c`，v1.9.0）的內容與脈絡

提案與排除的做法寫在 `sdd/archive/2026-12-23-web-themes/`，這裡只記重點。

- **使用者要求（2026-12-23）**：視覺風格做成可切換，加入使用者自己定版的「夜城」風格。硬規則：不要掃描線、掃描光束與雨絲；面板不透明；霓虹只在邊緣；動態慢而輕；可讀性優先於特效。改這個風格時要守住。
- **新增風格**：`theme.js` 的 `THEMES` 加一筆、寫 `theme-<id>.css`、在 `index.html` 引用、加進 `IndexPage.Assets`。`IndexPageTests` 會檢查漏掉的部分。
- **app.js 不要再寫死色碼**：儀表與橫條用 `--r-*`、`--b-*` 變數，否則換風格時不會跟著變。
- **CSS 優先順序**：`:is()` 的優先順序取括號裡最高的那個。夜城的切角元件把變數預設值寫在 `:where()`，各元件才蓋得過；原本全寫在 `:is()`，登入按鈕變成深底深字看不見。
- **切角（`clip-path`）會裁掉外側的陰影與焦點外框**，所以夜城的光暈畫在內緣，焦點外框用負的 `outline-offset`。

### UPS 監測（`edf687a`，v1.10.0）的內容與脈絡

- 使用者要求：把 UPS 的電壓與負載整合進 FanCenter。只讀取，沒有控制，也沒有停電警示（使用者還沒要求）。
- 為什麼不用 Windows 的電池介面：`Win32_Battery` 與 LHM 只有電量、電池電壓，沒有負載與輸入／輸出電壓。
- `Hardware/Ups/HidUps`：依 HID 電源裝置規格（用途頁 0x84／0x85）找 UPS，不綁廠牌。只呼叫 `HidD_GetFeature`，開啟時存取權限是 0，不要加上任何寫入（UPS 有關機、自我測試的指令，寫錯會斷電）。
- `Hardware/Ups/UpsProvider`：USB 讀取在自己的背景執行緒，每 2 秒一次，因為 UPS 沒回應時一次查詢可能卡住數秒，不能拖住風扇控制。`Update` 只發佈最近的值，超過 8 秒沒有新值就顯示無資料；中斷後自動重新開啟同一個路徑。
- 單位：HID 的電壓與功率 1 V、1 W 都是 10^7（CGS），換算在 `HidUps.Scale`。
- 新增 `DeviceKind.Ups` 與 `SensorRole.Ups*`；這些角色不參與控溫。總覽與狀態網頁各多一張 UPS 卡，模擬模式也有。
- v1.9.1 以前的狀態網頁服務不會顯示 UPS 卡，FanCenter 與網頁服務都要更新。
- 測試：`UpsTests`。

### 外接電源與主機用電估算（`edf687a`，v1.10.0）

- 使用者要求：監控外接顯示卡埠的電源（AOOSTAR AG03，內建 800 W，經 OCuLink 連接，也插在 UPS 上），能偵測的話也加入主機電源。
- AG03 的電源沒有出現任何 USB 或其他資料介面；AI X1 Pro 的內建電源也沒有任何讀數（EC、ACPI、LHM 都沒有輸入電壓或功率）。所以兩者都是推算，介面上要標示。
- `Hardware/ExternalPsuProvider` 只讀登錄表：加總顯示卡 `nvapi/input-*` 的功耗與電流，要排在 NVML 與 UPS 之後。預設關閉，設定鍵是 `ExternalPsuEnabled`、`ExternalPsuRatedWatts`、`ExternalPsuOnUps`（需重新啟動）。開發機已設為 true、800、true。
- 主機與其他設備 = UPS 平均 − 外接電源平均 ÷ 0.9。閒置時實測約 50–70 W（CPU 封裝 13–26 W）。不顯示占主機電源額定的百分比，因為裡面包含螢幕等設備。
- 測試：`ExternalPsuTests`。

---

## 4. Minisforum AI X1 Pro 硬體知識

- 機器：Ryzen AI 9 HX 370（Strix Point）、主機板 F8BAC、BIOS 1.08、Radeon 890M ＋ RTX A500、兩條 DDR5 SODIMM（有 SPD 溫度）、兩顆 NVMe SSD。
- EC 與 SMU 控制只對這個已知配置開放；BIOS 改版後簽章不符，就會自動拒絕寫入。

### EC（PawnIO `LpcACPIEC` 模組，連接埠 0x62／0x66，互斥鎖 `Global\Access_EC`）

| 位址 | 內容 |
|---|---|
| 0x09 | CPU 溫度（主風扇用它選段） |
| 0x05 | 主機板溫度，推測是副風扇的選段來源（**未確認**） |
| 0x04、0x06 | 未知 |
| 0x10–0x27 | 主風扇八段表：每段 3 個位元組（轉速、升溫門檻、降溫門檻）；轉速在 0x10、0x13、…、0x25 |
| 0x2F | CPU 風扇設定檔，簽章的一部分（0xB2） |
| 0x30–0x3B | 副風扇四段表：轉速在 0x30、0x33、0x36、0x39 |

- **主風扇**：BIOS 預設轉速 0/18/22/28/32/36/41/51 %，依 CPU 溫度從 0/25/45/54/66/80/87/96 °C 起分段（96 °C 以上也只有 51 %）。軟體只能調高：寫入值為 max(BIOS 預設, 保底值)。
- **副風扇**：吹記憶體與 SSD。BIOS 預設 14/18/22/41 %；門檻（升／降）為 38/0、48/38、91/48、100/90。**四個轉速位元組必須一起寫**：只寫 0x30 的話，機器一熱就失效（X1Pro-FanControl 踩過）。最低 14 %。
- **門檻就是簽章**：門檻溫度和已知值不同就拒絕寫入。執行中每 60 秒、以及睡眠喚醒後重新檢查。
- **交還時**寫回 BIOS 預設。沒有轉速計可以讀。
- **EC 與作業系統的競爭**：Windows 自己的 ACPI EC 驅動不使用 `Global\Access_EC`，交易偶爾會交錯，第一次實測時出現讀取逾時。處理方式：
  - 每筆交易最多試 3 次，每次等候 30 ms
  - 開始交易前先清掉殘留的回應
  - 判定「被改掉」之前先重讀一次確認

  在這台機器上，**每小時約 50 次重試屬於正常**，到目前沒有失敗。

### SMU（PawnIO `RyzenSMU` 模組，互斥鎖 `Global\Access_PCI`）

- MP1 信箱 0x3B10928／0x3B10978／0x3B10998。指令 0x14 STAPM、0x15 PPT Fast、0x16 PPT Slow。PM table 版本 0x5D0009。
- BIOS 原值 54/71/60 W。開放範圍 15–75 W（75 W 是使用者自己在 UXTU 用過的值，更高沒有驗證過）。
- 介面上合成一個瓦數 W：
  - W 等於原本三者的最大值：用原值
  - W 低於最大值：每個上限取 min(原值, W)
  - W 高於最大值：三個都設成 W
- 設定不會保存，睡眠或重開機後回到 BIOS 的值，引擎發現不符會重新套用。修改前先寫入 `recovery.json`。
- 不要借用 LHM 的 RyzenSmu 類別：它使用 LHM 內部的鎖，`Computer.Close()` 之後就失效。

### 記憶體溫度保護

- 記憶體約 81 °C 開始降頻。
- 副風扇的冷卻對象是記憶體與 SSD，安全轉速 60 %。
- 自動模式也守 75 °C 的極限：到 75 °C 強制拉高副風扇，降到 72 °C 以下才放開。
- 75／80 °C 發出警示。
- 智慧模式的預設條件（平衡）：記憶體目標 60 °C、臨界 72 °C；SSD 目標 70 °C、臨界 82 °C。

### 互斥鎖與 X1Pro-FanControl

- `Global\FanCenter.HardwareControl`：FanCenter 的單一控制者鎖（圖形介面和命令列的 `fan-test`／`power-test` 不能同時跑）。
- `Global\X1Pro-FanControl`：使用者另一個私人工具 X1Pro-FanControl（PowerShell 寫的副風扇溫控，沒有公開）的單一執行個體鎖。它在執行時，FanCenter 只監看、不控制。FanCenter 控制 EC 或 SMU 期間也持有這個鎖，讓對方啟動時自行結束。

---

## 5. 實機驗證紀錄

| 日期 | 項目 | 結果 |
|---|---|---|
| 2026-12-09 | 副風扇 60 %，15 秒 | 使用者耳朵確認（測了兩次，第二次在 EC 重試修正之後） |
| 2026-12-09 | CPU 功耗上限 60 W，15 秒 | 54/60/60 W，之後還原為 54/71/60 W |
| 2026-12-09 | 主風扇保底 50 %，15 秒 | 28 % → 50 %，使用者耳朵確認；結束後寫回 BIOS 預設 |
| 2026-12-09 | 測試後檢查 | 兩張表都是 BIOS 預設、簽章正常；SMU 54/71/60 W；沒有殘留的 `recovery.json` |
| 2026-12-09 | 全部改成智慧模式後常駐執行 | 主風扇與副風扇都由 FanCenter 控制，沒有警告；換成 v1.1.0、v1.2.0 時都正常交還、再接手 |
| 2026-12-09 | 第二台測試機：清掉 3090 熱點與核心模型後重啟（`865d508` 的程式碼） | 4 個風扇都取得控制，沒有警告；顯示記憶體接面模型保留（1239 筆、可信度 92%） |
| 2026-12-09 | 同上，3090 跑 AI 運算（320 W、核心負載 94%） | 先驗低估，熱點一度 90.6 °C（臨界 102 °C）；之後風扇 100%、功耗上限 350 → 321 W，熱點穩在 83.8 °C |
| 2026-12-09 | 同上，運算結束 | 3090 約 94 W、熱點 65 °C，兩個風扇降到 30 %；熱點模型開始學習（只有閒置點，可信度 41%），係數都在範圍內 |
| 2026-12-10 | 開發機（AI X1 Pro）更新成 v1.2.1 | 本機建置 0 警告、132 個測試通過；Release 檔 SHA-256 與 ProductVersion（`1.2.1+b48c02b`）相符；排程啟動後主風扇、副風扇都取得控制，啟動後約 45 秒內沒有警告 |
| 2026-12-10 | 第三台測試機（Dell OptiPlex Micro 7010）：Dell DDV 風扇（`8762999`） | CPU 風扇約 2000 RPM，命令列與介面都讀得到；風扇頁顯示「僅監控」與原因說明 |
| 2026-12-10 | 同上：列出所有磁碟（`0d0a213`） | 3 個磁碟：Micron 2500 NVMe 有溫度與健康；PLEXTOR SATA、USB 外接盒只有使用狀況；總覽的 SSD 溫度錶只有 Micron |
| 2026-12-10 | 同上：截圖模式在畫面外跑 4 分鐘 | 記錄檔沒有警告或錯誤，也沒有「連續 3 次讀不到溫度」 |
| 2026-12-10 | 同上：單一執行檔試跑（71.1 MB；建置時還沒 commit，ProductVersion 顯示 `1.2.1+dee6e60`，程式碼與 `0d0a213` 相同） | 各硬體來源正常，3 個磁碟與 Dell 風扇都有列出 |
| 2026-12-10 | 同上：v1.3.0 Release 的單一執行檔 | ProductVersion `1.3.0+3fed04f`，試跑正常，設定頁顯示版本 1.3.0；GitHub 上附件的 digest 與本機的 SHA-256 相同 |
| 2026-12-10 | 第二台測試機：NVAPI 唯讀探測（背景運算停止時，經使用者同意） | 電源拓撲只有 GPU／Board 兩項；PR #2594 的查詢可用（mode 0）；三路功耗加總和板卡總功耗完全相同（例如 19.43＋42.47＋43.93＝105.82 W），約 12.26 V；一次約 5 ms；沒有顯示驅動錯誤 |
| 2026-12-10 | 同上：`2b61555` 的命令列與圖形介面 | 3090 下出現 PCIe 插槽 17.1 W／1.39 A／12.27 V、8-pin #1 35.4 W／2.89 A、8-pin #2 41.1 W／3.35 A，加總 93.6 W 和 NVML 一致；來源顯示「NVIDIA NVAPI」；4070 Laptop 不建立；跑 6 分鐘沒有警告與顯示驅動錯誤。只在閒置時驗證 |
| 2026-12-10 | 同上：v1.4.0 Release 的單一執行檔（71.1 MB，內含 .NET 9.0.23） | ProductVersion `1.4.0+2f1a8b9`；截圖模式跑 25 秒：各供電輸入正常（PCIe 插槽 17.0 W、8-pin #1 35.3 W、8-pin #2 41.0 W），4 個風扇都取得控制、結束時交還，結束代碼 0，沒有警告；GitHub 上附件的 digest、從 `releases/latest` 重新下載的 SHA-256 都和本機相同 |
| 2026-12-10 | 開發機（AI X1 Pro）從 v1.2.1 更新成 v1.4.0 | 本機 Release 建置 0 警告、209 個測試通過；Release 檔的 SHA-256 與 GitHub 附件 digest、ProductVersion（`1.4.0+2f1a8b9`）相符，內含 .NET 9.0.23；`--exit` 後兩張轉速表寫回 BIOS 預設（v1.2.1 跑了約 6 小時 15 分，EC 重試 353 次）；排程啟動後 11 秒內主風扇、副風扇都取得控制，之後約 95 秒沒有警告；RTX A500 沒有可判斷的供電輸入（不建立，只記一行 Info）；Dell DDV 判定為非 Dell 系統；2 個 NVMe 都有溫度 |
| 2026-12-10 | 第二台測試機：10 Hz 唯讀取樣 60 秒（閒置約 105 W） | 驅動每 100 ms 更新；各路加總等於板卡總功耗；推算電壓每筆雜訊 1.2–2.5 mV；閒置資料解不出可靠的電阻 |
| 2026-12-10 | 同上：接頭電阻監測（`9f01e45` 的 Debug 建置） | 記錄檔有「接頭電阻監測：學習基準中」，NVML 狀態多了「1 張監測接頭電阻」；感測器頁有「接頭電阻基準學習進度」（閒置時 25%）與兩個「電阻變化」（還沒有數值）；設定頁顯示學習狀態與「重設電阻基準」；`power-rails.json` 有寫入，重新啟動後接著累積；命令列讀得到但不寫入；4 個風扇照常取得控制，沒有警告。還沒有高負載資料，基準尚未學會 |
| 2026-12-10 | 同上：v1.5.0 Release 的單一執行檔（71.2 MB，內含 .NET 9.0.23） | ProductVersion `1.5.0+41d9c1a`；截圖模式跑 30 秒：接頭電阻監測正常（只有閒置資料，學習進度停在 50%），4 個風扇都取得控制、結束時交還，結束代碼 0，沒有警告；GitHub 上附件的 digest、從 `releases/latest` 重新下載的 SHA-256 都和本機相同 |
| 2026-12-10 | 同上：接頭電阻監測的高負載實測（使用者的 AI 運算，約 11 分鐘） | 運算開始約 3 分鐘後學會基準（1338 筆，模型誤差 2.4 mV）；之後 8 分鐘高負載的摘要：8-pin #1 +0.1 mΩ、8-pin #2 +0.5 mΩ（注意門檻 3.2 mΩ）；唯讀的暫時程式在旁邊看到的即時值 +0.1–+0.7 mΩ；沒有警告 |
| 2026-12-10 | 開發機（AI X1 Pro）從 v1.4.0 更新成 v1.5.0 | 本機 Release 建置（`878623d`）0 警告、241 個測試通過；Release 檔的 SHA-256 與 GitHub 附件 digest、ProductVersion（`1.5.0+41d9c1a`）相符，內含 .NET 9.0.23；`--exit` 後兩張轉速表寫回 BIOS 預設（v1.4.0 跑了約 2 小時，EC 重試 103 次）；排程啟動後 10 秒內主風扇、副風扇都取得控制，之後約 96 秒沒有警告；RTX A500 沒有可判斷的供電輸入，所以沒有接頭電阻監測，也不會產生 `power-rails.json` |
| 2026-12-14 | 開發機：狀態 API 的模擬模式測試（`status-web` 的單一執行檔，`--simulate --timescale 20`） | `/api/status` 200、`schema` 1、3 個裝置；POST 回 405、未知路徑 404、`Host: evil.example` 回 421；只綁定 127.0.0.1:8765；設定頁顯示「提供中」；結束代碼 0 |
| 2026-12-14 | 開發機（AI X1 Pro）從 v1.5.0 換成本機建置 `1.6.0-dev+878623d`（`status-web` 未 commit 的工作目錄） | Release 建置 0 警告、245 個測試通過；`--exit` 後兩張轉速表寫回 BIOS 預設（v1.5.0 這次跑了約 16 小時，EC 重試 997 次）；排程啟動後本機狀態 API 立即啟動，11 秒內主風扇、副風扇都取得控制；SMU PM table 0x5D000B，54/71/60 W；`/api/status` 有 11 個裝置 |
| 2026-12-14 | 開發機：安裝狀態網頁服務（`tools/install-web.ps1`） | 服務以 LocalService 執行、延遲自動啟動，只聽 127.0.0.1:8766；`/healthz` 回 `ok`；沒帶金鑰 401（錯的金鑰 401、表單格式 415 是在同一份程式的測試執行個體上驗證的）；登入 204 並設定 HttpOnly／Secure／SameSite=Lax 的 Cookie；Bearer 讀得到 11 個裝置；資料夾權限只有 SYSTEM、Administrators、服務 SID 與安裝的使用者；事件記錄有啟動訊息 |
| 2026-12-14 | 同上：經 Cloudflare Tunnel 從外部連線 | `/healthz` 200（`Server: cloudflare`）；沒帶金鑰 401、錯的金鑰 401；登入 204、Cookie 帶 Secure／HttpOnly／SameSite=Lax；用 Cookie 讀狀態 11 個裝置、歷史 200 且 `no-store`；登入成功與失敗的記錄是訪客的公開 IP（`CF-Connecting-IP`），不是 127.0.0.1。原本 `http://` 也回 200（網域沒開 Always Use HTTPS），改成網頁服務自己 308 轉 https 並加 HSTS 後重測：GET 與 POST 都 308，本機直連不受影響；Chrome 開 `http://` 網址會轉到 https 的登入頁，沒有 CSP 錯誤 |
| 2026-12-14 | 同上：無頭 Edge 實際登入（桌面深色／淺色、手機寬度） | 登入後 5 張趨勢圖、提示框正常；`document.cookie` 是空的（HttpOnly）；重新整理後免登入；除了登入前那一次 401 沒有主控台錯誤 |
| 2026-12-14 | 開發機：HUD 外觀（`07e219d`，測試執行個體讀實機的本機 API） | 無頭 Edge 1440／1024／390 寬：6 個弧形儀表（GPU 核心、CPU 封裝、DIMM ×2、SSD ×2）與 2 個風扇；數值、目標三角形、預測點、臨界區段的位置正確；扇葉角度持續改變，弧線 `stroke-dasharray` 與光點 `transform` 隨數值更新；窄螢幕改單欄、沒有水平捲動；滑過趨勢圖有提示框；除了登入前那一次 401 沒有主控台錯誤 |
| 2026-12-14 | 同上：經 Cloudflare 的快取 | 伺服器對 app.js 送 `no-cache`，經 Cloudflare 後變成 `max-age=14400`（`cf-cache-status` MISS／REVALIDATED），HTML 維持 `no-cache`。加內容雜湊（`a145355`）後首頁引用 `app.js?v=…`、`app.css?v=…`：帶版本的網址 200、HEAD 200、Brotli 壓縮、CSP 照舊 |
| 2026-12-14 | 開發機從本機建置換成 v1.6.0 Release 檔案（FanCenter 與狀態網頁服務；中間裝過未發佈的 `688c830`、`e7ae2c9` 建置） | 本機 Release 建置 0 警告、245 個測試通過；GitHub 附件下載回來的 SHA-256 與 digest 相符，ProductVersion `1.6.0+5f64858`，內含 .NET 9.0.23；網頁服務用 Release 的 zip 以 Windows PowerShell 5.1 更新，金鑰與歷史保留；`--exit` 1 秒內結束、兩張轉速表寫回 BIOS 預設（EC 重試 61 次）；排程啟動後本機狀態 API 立即啟動，11 秒內主風扇、副風扇都取得控制，沒有警告；外部經 Cloudflare 讀到兩邊都是 `1.6.0+5f64858`、11 個裝置，`http://` 仍 308 |
| 2026-12-19 | 開發機（外接 RTX 3090）：診斷智慧控溫轉速不足（唯讀：狀態網頁的歷史、`/api/status`、`config.json`、`models.json`） | 感測正常。三個原因見〈3.〉的「同卡風扇同步與模型修正」。另外熱點比核心高 24–26°C（有「熱點溫差過大」警示），可能是導熱材料的問題，不在程式範圍 |
| 2026-12-19 | 開發機從 v1.6.0 更新成 v1.6.1（FanCenter 與狀態網頁服務） | 本機 Release 建置 0 警告、252 個測試通過。GitHub 附件的 digest 與本機 SHA-256 相同，ProductVersion `1.6.1+c25a46e`，內含 .NET 9.0.23。`--exit` 1 秒內結束：兩張轉速表寫回 BIOS 預設，兩個 GPU 風扇交還驅動，3090 功耗上限還原為 350 W（v1.6.0 這次跑了約 18 小時 45 分，EC 重試 1006 次）。排程啟動後本機狀態 API 立即啟動，11 秒內 4 個風扇都取得控制，沒有警告。`/api/status` 有 12 個裝置，溫度條件有 `correction`（閒置時是 0）。`config.json` 在取得控制時被寫回（既有行為），內容和更新前相同。網頁服務用 Release 的 zip 以 Windows PowerShell 5.1 更新，金鑰與歷史保留。外部經 Cloudflare 讀到兩邊都是 `1.6.1+c25a46e`；首頁引用新的 `app.js?v=0565daaba6e3`；沒帶金鑰 401；`http://` 仍 308 |
| 2026-12-22 | 開發機更新成本機建置 `1.7.0-dev+359996a`（`gpu-memory-usage` 分支，未提交；FanCenter 與狀態網頁服務） | Debug 與 Release 建置 0 警告、264 個測試通過，內含 .NET 9.0.23。`--exit` 1 秒內結束，兩張轉速表寫回 BIOS 預設、兩個 GPU 風扇交還驅動。換檔前用新版在實機截了一張總覽（約 10 秒，結束時同樣交還硬體）。排程啟動後 6 秒內 4 個風扇都取得控制，沒有警告。`/api/status`：3090 的顯示記憶體 23860 / 24576 MB、共用 29752 MB（沒有上限）；890M 756 / 4096 MB、共用 280 / 75079 MB，每個角色各一個感測器。網頁服務以 Windows PowerShell 5.1 執行 `tools\install-web.ps1` 更新，金鑰與歷史保留；本機與經 Cloudflare 讀到的 `app.js?v=f45dca6ca040` 都和建置的檔案相同；無頭 Edge 截圖（桌機與手機寬度）兩張卡都有新的兩列 |
| 2026-12-22 | 開發機從 `1.7.0-dev` 更新成 v1.7.0（FanCenter 與狀態網頁服務） | 本機 Release 建置 0 警告、264 個測試通過。GitHub 附件的 digest 與本機 SHA-256 相同，ProductVersion `1.7.0+e9f65a2`，內含 .NET 9.0.23。`--exit` 1 秒內結束，排程啟動後 10 秒內 4 個風扇都取得控制，沒有警告。`/api/status` 有 13 個裝置：多出來的是 USB 連接的 UPS，Windows 把它當成電池，LHM 讀得到電量與電池電壓（容量是固定的 100 mWh，不是實際值）。兩張卡的記憶體角色各一個感測器。網頁服務用 Release 的 zip 以 Windows PowerShell 5.1 更新，金鑰與歷史保留。外部經 Cloudflare 讀到兩邊都是 `1.7.0+e9f65a2`；首頁引用 `app.js?v=f45dca6ca040`（app.js 和 `1.7.0-dev` 相同）；沒帶金鑰 401；`http://` 仍 308 |
| 2026-12-22 | 開發機的狀態網頁服務更新成本機建置 `1.8.0-dev+7012932`（內容和 `073400d` 相同，當時還沒提交；FanCenter 本身沒動） | Debug 與 Release 建置 0 警告、337 個測試通過（之後再加 1 個同時送出的測試，共 338 個）。`settings.json` 啟用入口網站登入，私鑰檔權限只有 SYSTEM、Administrators、服務 SID；再安裝一次後 `kid`、權限、設定都不變，存取金鑰與歷史保留。用 Python 扮演入口網站、經 Cloudflare 測試：有效的內容 303 到 `/`，Cookie 是 HttpOnly／Secure／SameSite=Lax、12 小時，讀得到 13 個裝置；重放、Origin 是 null 或沒有、`aud` 錯誤、過期、金鑰錯誤、啟動 60 秒內都是 400 且沒有 Cookie；沒帶 Cookie 401，`http://` 仍 308。事件記錄沒有金鑰或密文。無頭 Edge 在測試執行個體上走過新分頁表單 POST。還沒有從實際的入口網站按過 |
| 2026-12-22 | 開發機更新成 v1.8.0（FanCenter 與狀態網頁服務） | 本機 Release 建置 0 警告、338 個測試通過。GitHub 附件的 digest 與本機 SHA-256 相同，ProductVersion `1.8.0+2a44998`，內含 .NET 9.0.23。`--exit` 1 秒內結束（EC 重試 82 次），排程啟動後 12 秒內 4 個風扇都取得控制，沒有警告，`config.json` 沒有改變。網頁服務用 Release 的 zip 以 Windows PowerShell 5.1 更新，存取金鑰、私鑰、`settings.json` 都不變，`kid` 相同。經 Cloudflare 重跑入口網站登入的測試，結果和上一列相同；兩邊都是 `1.8.0+2a44998`、13 個裝置 |
| 2026-12-23 | 開發機的狀態網頁服務更新成本機建置 `1.9.0-dev+9a547fe`（內容和 `40c619c` 相同，當時還沒提交；FanCenter 本身沒動，仍是 v1.8.0） | Debug 與 Release 建置 0 警告、340 個測試通過。服務中斷約 2 秒，存取金鑰、`settings.json`、`kid`、歷史（48 個序列）都保留，13 個裝置、4 個風扇由軟體控制。經公開網址：4 個腳本與樣式都帶內容雜湊而且內容和建置相同；沒有金鑰 401、http 308；無頭 Edge 換風格、重新整理後保留、換回預設都正常，390 寬沒有水平溢出。還沒在實機手機上確認流暢度與耗電 |
| 2026-12-23 | 開發機的狀態網頁服務更新成 v1.9.0（FanCenter 本身維持 v1.8.0，因為功能相同，不必停止風扇控制） | 本機 Release 建置 0 警告、340 個測試通過。GitHub 附件的 digest 與本機 SHA-256 相同，ProductVersion `1.9.0+7ace078`，`FanCenter.exe` 內含 .NET 9.0.23。用下載回來的 zip 以 Windows PowerShell 5.1 更新，存取金鑰、`settings.json`、`kid`、歷史都保留，事件記錄沒有警告。經公開網址：4 個腳本與樣式和發布檔相同，沒有金鑰 401、http 308，390 寬換風格與重新整理都正常 |
| 2026-12-23 | 開發機的 FanCenter 也更新成 v1.9.0（使用者要求；程式和 v1.8.0 相同，只有版本號不同） | 安裝的檔案與 GitHub 附件的 SHA-256 相同。`--exit` 1 秒內結束：兩張轉速表寫回 BIOS 預設、兩個 GPU 風扇交還驅動（v1.8.0 這次跑了約 31 小時，EC 重試 2302 次）。排程啟動後 8 秒內 4 個風扇都取得控制，沒有警告；`config.json` 與 `models.json` 沒有改變，經公開網址讀到 13 個裝置、沒有警示。重新啟動後 20 秒內，CPU 的模型修正升到上限附近（+24–25°C，可信度顯示 0%），見〈8.〉 |
| 2026-12-23 | 開發機的 FanCenter 更新成 v1.9.1（先裝同一個檔案、實機確認後才公開發布） | Debug 與 Release 建置 0 警告、393 個測試通過。安裝的檔案與 GitHub 附件的 SHA-256 相同，ProductVersion `1.9.1+80f062f`，內含 .NET 9.0.23。`--exit` 1 秒內結束，排程啟動後 12 秒內 4 個風扇都取得控制，`config.json` 沒有改變。觀察 200 秒（中間跑測試當 CPU 負載，最高 88°C）：8 個溫度都沒有漏讀，沒有警示與警告。CPU 的模型修正一開始仍到 +25°C，因為舊的 `models.json` 沒有先驗的誤差紀錄；收到第一筆準穩態樣本後立刻降到 +5.8°C（先驗誤差約 20°C、學到的模型約 5°C），之後紀錄在檔案裡。用更新後的模型重播最近 30 分鐘的實機資料：修正頂到上限的時間 1600 → 0 秒 |
| 2026-12-23 | 開發機的狀態網頁服務也更新成 v1.9.1（使用者要求；功能和 v1.9.0 相同） | 用 GitHub 下載回來的 zip 以 Windows PowerShell 5.1 更新，中斷約 2 秒。存取金鑰、`settings.json`、私鑰、歷史（48 個序列）都保留，`kid` 相同，事件記錄沒有警告。經公開網址：兩邊都是 `1.9.1+80f062f`、13 個裝置、4 個風扇由軟體控制，4 個腳本與樣式和發布檔相同，沒有金鑰或金鑰錯誤 401、http 308 |
| 2026-12-29 | 開發機：UPS 監測（`ups-monitor` 分支，只單獨執行 `UpsProvider`，沒有停掉常駐的 FanCenter） | Debug 與 Release 建置 0 警告、414 個測試通過。CyberPower CP1500PFCLCDa：開啟 61 ms；負載 33–46%、338–463 W、輸入與輸出 115 V、電池 27.2 V，負載和瓦數（額定 1000 W）一致。沒有用外接電表核對。桌面總覽（模擬模式）與狀態網頁（1440／390 寬，含模擬的電池供電狀態）截圖正常。沒有實測拔掉 USB 與真的停電 |
| 2026-12-29 | 開發機：外接電源與主機用電估算（同一分支，用常駐 v1.9.1 狀態 API 的供電輸入讀數餵給新的 `ExternalPsuProvider`，沒有停掉常駐版） | Debug 與 Release 建置 0 警告、423 個測試通過。閒置：電源輸出約 8 W、12.35 V，主機與其他 57–71 W。3090 高負載（40 秒矩陣運算，同時使用者的 LLM 也在運算）：326–369 W、12.06–12.13 V、占 800 W 的 41–46%，UPS 422–463 W，主機與其他 61–71 W，和閒置時一致，所以 90% 效率的假設可用。熱點最高 79.4 °C，沒有警示。設定頁、總覽（模擬模式）與狀態網頁截圖正常；電壓偏低的警示只有單元測試 |
| 2026-12-29 | 開發機的 FanCenter 與狀態網頁服務都更新成 `ups-monitor` 的本機建置 `1.10.0-dev` | `--exit` 約 1 秒結束，啟動後 13 秒內 4 個風扇都取得控制，`config.json` 只多了三個外接電源設定。狀態 API 沒有警示；UPS 65 W、輸入與輸出 116 V，外接電源約 8 W、12.38 V，主機與其他約 48 W。網頁服務保留金鑰，3 個網頁檔案和原始碼相同，本機與公開網址的 healthz 都是 200、首頁有新的卡片區 |
| 2026-12-29 | v1.10.0 發布 | Debug 與 Release 建置 0 警告、423 個測試通過。同時執行兩種組態的測試時，Release 有一次 1 個失敗（沒留下測試名稱）；之後完整重跑 37 次都通過，沒有找到原因。猜測是用真實時間的測試（例如 `EcProtocolTests.BusyEcIsRetriedForWrites`，只有 15 ms 的餘裕），再發生時先留下完整輸出。ProductVersion `1.10.0+205863d`，內含 .NET 9.0.23；執行檔以模擬模式截圖、網頁服務從 zip 解壓縮後在另一個連接埠執行都正常；GitHub 附件的 digest 與本機 SHA-256 相同 |

---

## 6. 開發機部署現況（AI X1 Pro）

- **硬體變動**：2026-12-18 起外接 RTX 3090 FE（兩個風扇、可調功耗上限、讀得到各供電輸入，接頭電阻監測已學會基準）。NVML 只看到這一張，RTX A500 沒有出現。3090 的熱點比核心高 24–26°C（見〈5.〉）。
- **安裝位置**：`C:\Program Files\FanCenter\FanCenter.exe`。放在 Program Files，是因為排程以最高權限執行，執行檔不能放在一般程式就能覆寫的位置。
  - 2026-12-29 起是 v1.10.0 發布前的本機建置（程式碼和 v1.10.0 相同，只差版本號；Release 的檔案在 `publish\release-1.10.0\`，還沒換上）：`1.10.0-dev+3656839…`（建置時還沒提交，所以 commit 顯示的是分支起點），SHA-256 `e25bd44a92ccbd97e9c139ae6d57902ca1a116d21b8af8c4279ae2bd7a2c4ad8`，內含 .NET 9.0.23，檔案在 `publish\ups-1.10.0-dev\`。
  - **還原成 v1.9.1**：用 `publish\ups-1.10.0-dev\rollback\`（v1.9.1 執行檔與更新前的 `config.json`）或 `publish\release-1.9.1\`，照下面的更新步驟 5、6 換回去；網頁服務用 `publish\release-1.9.1\` 的 zip 再安裝一次。
  - 2026-12-23 23:33 到 2026-12-29 是 v1.9.1 的 Release 檔案：`1.9.1+80f062f`，SHA-256 `f51ee65888edecc0c93318d68cffe3ae54b18f318796b7bca4a2e5b94e98c979`，與 GitHub 附件相同，內含 .NET 9.0.23。工作目錄的 `publish\release-1.9.1\` 有同樣的兩個附件。
  - **還原成 v1.9.0**：用 `gh release download v1.9.0` 或工作目錄 `publish\release-1.9.0\` 裡的檔案，照下面的更新步驟 5、6 換回去。`models.json` 不必動，v1.9.0 讀得懂新的檔案。
  - 2026-12-23 19:00 到 23:32 是 v1.9.0 的 Release 檔案：`1.9.0+7ace078`，SHA-256 `e3a41a3893728aa2e130236917ac6ba8b4b07c0b94b5384b6cdb1c56d20abc85`，與 GitHub 附件相同，內含 .NET 9.0.23。工作目錄的 `publish\release-1.9.0\` 有同樣的兩個附件。
  - **還原成 v1.8.0**：用 `gh release download v1.8.0` 或工作目錄 `publish\release-1.8.0\` 裡的檔案，照下面的更新步驟 5、6 換回去。FanCenter 本身兩版功能相同。
  - 2026-12-22 11:37 到 2026-12-23 18:59 是 v1.8.0 的 Release 檔案：`1.8.0+2a44998`，SHA-256 `0fb28747912264756c289a5702781b060bf2c6c1c4fe914df954ba326447fe2e`，與 GitHub 附件相同，內含 .NET 9.0.23。工作目錄的 `publish\release-1.8.0\` 有同樣的兩個附件。
  - **還原成 v1.7.0**：用 `gh release download v1.7.0` 或工作目錄 `publish\release-1.7.0\` 裡的檔案，照下面的更新步驟 5、6 換回去。FanCenter 本身兩版功能相同。
  - 2026-12-22 09:54 到 11:37 是 v1.7.0 的 Release 檔案：`1.7.0+e9f65a2`，SHA-256 `2e94f6822df89bb7f2f9958f12ed6314d5391f8d155e72c948d11aa51ecf8e4f`，與 GitHub 附件相同，內含 .NET 9.0.23。工作目錄的 `publish\release-1.7.0\` 有同樣的兩個附件。
  - 同一天 09:45–09:54 裝的是發布前的本機建置 `1.7.0-dev+359996a`（程式碼和 v1.7.0 相同，只差版本號）。
  - **還原成 v1.6.1**：用 `gh release download v1.6.1` 或工作目錄 `publish\release-1.6.1\` 裡的檔案，照下面的更新步驟 5、6 換回去。v1.6.1 沒有顯示記憶體的角色，網頁會直接不顯示那兩列。
  - 2026-12-19 09:41 到 2026-12-22 09:44 是 v1.6.1 的 Release 檔案：`1.6.1+c25a46e`，SHA-256 `8abfd716ba6068ae64965031f4ca50cddeb937aaa09be4563c818bbeb2e4c85d`，與 GitHub 附件相同，內含 .NET 9.0.23。
  - 之前是 v1.6.0 的 Release 檔案（SHA-256 `2a2a56e770f8ff22f7e057e3ac8e63030dd6bedb32dd24670152e97e3d7e51d9`）。
  - **還原成 v1.6.0**：用 `gh release download v1.6.0` 或工作目錄 `publish\release-1.6.0\` 裡的檔案（`publish\` 不進 git），照下面的更新步驟 5、6 換回去。v1.6.0 的狀態 API 沒有 `correction` 欄位，網頁會直接不顯示修正。
  - 更早的 v1.5.0 在 `publish\status-web\rollback\`，另有加狀態 API 之前的 `config.json` 備份。
- **本機狀態 API**：2026-12-14 為了狀態網頁，在 `config.json` 加上 `"StatusApiEnabled": true`、`"StatusApiPort": 8765`（等於設定頁勾選「提供本機狀態 API」），其他設定沒動。
- **外接電源設定**：2026-12-29 依使用者要求，在 `config.json` 加上 `"ExternalPsuEnabled": true`、`"ExternalPsuRatedWatts": 800`、`"ExternalPsuOnUps": true`，其他設定沒動。
- **狀態網頁服務** `FanCenterWeb`（顯示名稱「FanCenter 狀態網頁」）：`C:\Program Files\FanCenter\Web\`，2026-12-29 起是 `1.10.0-dev`（從 `publish\ups-1.10.0-dev\web\` 更新，多了 UPS 與外接電源卡；要還原就用 `publish\release-1.9.1\` 的 zip 再安裝一次），LocalService、延遲自動啟動、127.0.0.1:8766；金鑰、歷史、`settings.json`（啟用入口網站登入）與 `handoff-key.bin` 在 `%ProgramData%\FanCenter\Web\`。更新：下載新版 zip 解壓縮後執行裡面的 `install-web.ps1`，或 `dotnet publish src\FanCenter.Web -c Release -o publish\web` 後執行 `tools\install-web.ps1`（都會保留金鑰與歷史）。
- **對外連線**：這台的 cloudflared 是 Windows 服務，通道由 Cloudflare 儀表板管理（不是本機設定檔），要新增公開網址只能在儀表板操作（2026 年起在「Networking → Tunnels」，不在 Zero Trust 底下；新增「Published application」路由會自動建立 CNAME）。2026-12-14 經使用者同意，在既有通道加了一個公開網址指向 `http://127.0.0.1:8766`。目前的對應可以從 cloudflared 的本機指標埠 `/config` 唯讀查看。網址屬於使用者的私人網域，不寫在這裡。
- **登入排程** `\FanCenter`：登入 5 秒後，以最高權限執行 `--minimized`。XML 和 `Infrastructure/Autostart.cs` 產生的完全相同，所以設定頁的「登入 Windows 時自動啟動」會顯示為已勾選。
- **設定**（`%APPDATA%\FanCenter\config.json`）：2026-12-09 起依使用者要求「先都使用智慧模式看看」，是試用期，要不要維持由使用者決定：
  - 主風扇、副風扇：智慧模式，原本是平衡設定檔；2026-12-14 讀到的是「效能」設定檔（做狀態網頁的工作階段沒有動過設定；照規則不要自己改回）
  - CPU 功耗上限：智慧功耗調節
  - 2026-12-19 讀到的狀態：
    - 4 個風扇（主風扇、副風扇、3090 的兩個風扇）都是智慧模式、效能設定檔，3090 的兩個風扇最低 30%。
    - 目標溫度是用偏移調高的：CPU 90°C、3090 熱點與記憶體接面 90°C、核心 89°C（臨界 90°C）、記憶體模組 65°C。設定檔最後一次修改是 2026-12-18 15:23，不知道是誰改的。
    - CPU 與 GPU 的功耗上限都是智慧調節。
    - **使用者 2026-12-19 明確要求維持 90°C，不要改。**
- **X1Pro-FanControl**：它的登入排程已在 2026-12-09 依使用者要求刪除，由 FanCenter 取代。排程 XML 備份在使用者的家目錄，不在這個儲存庫。
  - 2026-12-09 16:57 FanCenter 正常結束（記錄沒寫原因；16:53、16:54 各有一筆等不到 `Global\Access_EC` 的警告）。17:09 另一個工作階段不知道 X1Pro-FanControl 已被取代（它自己的交接文件當時沒寫），用它的 `-Install` 把排程裝回去並啟動，到 12-10 07:51 都是它在控制副風扇。
  - 2026-12-10 07:51 經使用者同意，用 X1Pro-FanControl 的 `-Uninstall` 結束並移除排程（兩張風扇表先寫回 BIOS 預設），換成 v1.2.1 後用排程啟動 FanCenter。兩邊的交接文件現在都寫明了不要把 X1Pro-FanControl 裝回去。
- **更新步驟**（v1.2.0、v1.2.1、v1.4.0、v1.5.0 都是這樣裝的；v1.6.0 到 v1.9.1 是發佈者自己建置的同一個檔案，裝好後再比對 GitHub 附件的 SHA-256）：
  1. `git fetch`；檢查新 commit 對硬體的影響（有沒有新的 EC／SMU 寫入、有沒有開啟 LHM Storage）
  2. 在本機建置，跑完全部測試
  3. `gh release download <tag> -R Cary5031/FanCenter -p FanCenter.exe -D <新的空資料夾>`
  4. 比對 SHA-256，確認 ProductVersion 的 commit 正確
  5. 執行 `"C:\Program Files\FanCenter\FanCenter.exe" --exit`，等行程結束
  6. 把新的執行檔複製進去，再 `Start-ScheduledTask FanCenter`
  7. 看事件記錄：每個風扇（外接 3090 之後是 4 個）都出現「取得風扇控制」，而且沒有警告

### 第二台測試機（MSI Prestige 16 筆電 + RTX 3090 外接顯示卡）

- 硬體：筆電 EC 的 CPU／GPU 風扇（實驗性支援）、RTX 4070 Laptop（閒置時進入 D3 休眠，FanCenter 不會喚醒它）、經 Thunderbolt 外接的 RTX 3090 Founders Edition（`SUBSYS_147D10DE`；兩個風扇、可調功耗上限；卡上是 12-pin，原廠轉接線接兩個 8-pin）。
- **執行位置**：直接執行工作目錄的 Debug 建置 `src\FanCenter.App\bin\x64\Debug\net9.0-windows\FanCenter.exe`，登入排程 `\FanCenter` 也指向這個檔案（`--minimized`）。執行中無法建置 Debug（檔案被鎖住），要先 `--exit`。
- 目前跑的是 v1.5.0（工作目錄的 Debug 建置，ProductVersion `1.5.0+41d9c1a`）。`8ef28fd` 只改學會基準時的記錄訊息，基準已經學會，所以沒有重新部署。
- 環境：.NET SDK 9.0.304（只知道 .NET 9.0.8，發佈單一執行檔時要指定 `RuntimeFrameworkVersion`，見〈2.〉）。
- 設定：3090 兩個風扇是智慧模式、效能設定檔；筆電兩個風扇是智慧模式。都是使用者的選擇，不要改。
- 2026-12-09 經使用者同意，從 `%APPDATA%\FanCenter\models.json` 刪掉 3090 熱點與核心共 4 筆模型（兩個風扇 × 兩個溫度），讓它們重新學習。備份是同一個資料夾的 `models.json.bak-20261209-232426`。

### 第三台測試機（Dell OptiPlex Micro 7010 桌機）

- 硬體：Core i5-13500T、Intel UHD 770 內顯（沒有獨立顯示卡）、主機板 0KYWH7、BIOS 1.38.0、兩條 DDR4 SODIMM（沒有溫度感測器）、Micron 2500 NVMe 2 TB、PLEXTOR PX-256M6Pro（SATA）、USB 外接盒（Realtek RTL9210B-CG）。
- 風扇只有 CPU 風扇，經 DDV 唯讀；**使用者決定維持僅監控**（見〈3.〉）。
- 執行方式：沒有安裝、沒有登入排程，手動執行工作目錄的 Release 建置（`src\FanCenter.App\bin\x64\Release\net9.0-windows\FanCenter.exe`）或單一執行檔（`publish\win-x64\FanCenter.exe`，和 v1.3.0 Release 的檔案相同，SHA-256 `fe21124546db6da679f907718c7f8765eb693578fea43a8073e88b8404c7c600`）。執行中無法建置 Release（檔案被鎖住），要先 `--exit`。
- 設定：引擎替 Dell 風扇自動產生的自動模式設定（`AutoGenerated`），使用者決定保留。
- 環境：已安裝 .NET 9 Desktop Runtime 9.0.23；建置用 .NET SDK 11（這台沒有 SDK 9）。

---

## 7. 測試技巧與踩過的坑

- **唯讀確認狀態**：`fancenter x1pro-dump`。
- **`fan-test`／`power-test`**：圖形介面執行中時無法使用（單一控制者鎖），要先 `--exit`，測完再重新啟動排程。
- **`monitor` 的記錄層級**：只寫 Warning 層級的記錄，要加 `--verbose` 才會顯示；量測 EC 重試次數改看圖形介面的記錄（Info 層級）。
- **截圖模式**（`--screenshot`）：會啟動另一個執行個體；常駐版執行中時，會被單一執行個體鎖擋下來。視窗高度會被限制在約 1100 px，看不到的部分要在等待期間用 UI Automation 的 ScrollPattern 捲動。
- **操作執行中的常駐版**：
  - 再執行一次 `FanCenter.exe`（不加參數），就會叫出它的視窗。
  - 左側導覽的 RadioButton 沒有 Name，要找「子元素 TextBlock 是『風扇』」的那一個，再用 SelectionItemPattern 選取。
  - 設定檔按鈕的 Name 是「靜音／平衡／效能」。
  - 關閉視窗等於縮到系統匣，不會結束程式。
- **截取視窗畫面**：用 `PrintWindow(hwnd, hdc, 2)`，搭配每個螢幕各自的 DPI 感知（`SetThreadDpiAwarenessContext(-4)`）。在 PowerShell 7 裡不要用 `Add-Type` 編譯含 System.Drawing 型別的 C#（會出現 CS0012）；只用 P/Invoke，System.Drawing 在執行時載入。
- **總覽的「啟用智慧控溫」**：會把**所有**風扇切成智慧模式；「智慧功耗調節」有勾時，連功耗上限也一起切換。只想改單一風扇，要在風扇頁改。
- **找 X1Pro-FanControl 的行程**：它是 `conhost --headless` 底下的 `pwsh`，用行程名稱找不到，要比對命令列。
- `git` 出現「LF will be replaced by CRLF」警告是 autocrlf 造成的，不影響內容。
- **截圖模式的 UI Automation**：視窗不在工作列，`MainWindowHandle` 是 0，要從桌面（`AutomationElement.RootElement`）的子視窗依 ProcessId 找。感測器頁下方的裝置不用捲動，在搜尋框（Edit，ValuePattern）輸入裝置名稱就會篩選出來。
- **在畫面外長時間執行**：`--delay` 最多 600 秒，可以當成「跑幾分鐘、截圖後自動結束」，再看記錄檔有沒有警告。
- 給 Windows PowerShell 5.1 執行、含中文的 .ps1 要存成含 BOM 的 UTF-8；沒有 BOM 會被當成系統字碼頁（Big5）讀，字串會壞掉。
- Windows PowerShell 5.1 以 `-File` 執行時，`param()` 預設值裡的 `$PSScriptRoot` 是空字串（pwsh 正常），用它組路徑會在參數繫結時就失敗；要在腳本主體裡決定（`tools/install-web.ps1` 就是這樣做）。
- **網頁服務的 zip 要用 PowerShell 7 的 `Compress-Archive` 壓縮**：Windows PowerShell 5.1 會用反斜線當路徑分隔，部分解壓縮工具會解錯。
- Windows PowerShell 5.1 呼叫原生程式時不會跳脫參數裡的雙引號（pwsh 7.3 起會），`sc.exe ... binPath= "\"C:\Program Files\...\" --參數"` 這種參數在 5.1 會被拆壞、sc.exe 只印出用法。`tools/install-web.ps1` 改成自己組命令列，再用 `ProcessStartInfo` 執行。
- **狀態網頁的畫面檢查**：用無頭 Edge（`--headless --remote-debugging-port=<port>`）加上 Node 透過 CDP 登入、截圖（只有深色主題；手機用 `setDeviceMetricsOverride`）。金鑰用環境變數傳給腳本，不要印出來。另外開一個測試執行個體（`--Web:Port=8767 --Web:DataDirectory=<暫存資料夾>`）就不會動到正式服務的金鑰與歷史；把正式服務的 `history.json.gz` 複製進暫存資料夾，6／24 小時的圖才有資料。確認動畫：隔幾百毫秒讀兩次 `.spinner > g` 的 `transform` 與 `.gauge .arc` 的 `stroke-dasharray`（無頭模式的 `requestAnimationFrame` 很慢，只看有沒有變）。測試執行個體也會寫進事件記錄的 `FanCenterWeb` 來源（例如「已產生新的存取金鑰：<暫存資料夾>」），不是正式服務的訊息。
- `dotnet build` 的輸出沒有 `wwwroot`，`FanCenter.Web` 要從 `dotnet publish` 的輸出執行；發佈時加 `-p:Version=…`，否則版本顯示 `Directory.Build.props` 的版本。
- `sc.exe qc` 的輸出在 PowerShell 裡中文顯示名稱會變亂碼（字碼頁），實際沒問題；用 `(Get-Service FanCenterWeb).DisplayName` 確認。
- **用實機學到的模型重現控溫問題**（v1.6.1 的做法，重播工具是暫時的、沒有留在專案）：
  1. 把 `models.json` 複製到暫存資料夾，鍵改成模擬器的名稱。例如 `gpu:nvidia-geforce-rtx-3090#0/fan/1|gpu:nvidia-geforce-rtx-3090#0/temperature/2` 改成 `gpu:sim-rtx-3090#0/fan/1|gpu:sim-rtx-3090#0/hotspot`；`temperature/3` 對應 `memory`，`temperature/0` 對應 `core`。
  2. 用 `new SimulatedProvider(script, gpu: new GpuThermalPlant { … })` 指定熱模型，再傳給 `SimulationBench.Run(..., models: new ModelStore(暫存檔), provider: …)`。外接卡的參數與 LLM 突發負載腳本見 `OptimisticModelRegressionTests`。
  3. 使用者的 `models.json` 不能放進儲存庫。回歸測試用的是合成的模型。
- `dotnet test` 指定單一專案時，`FanCenter.Core` 會建置到沒有 `x64` 的 `bin\Debug`（和方案的輸出路徑不同）。要從 `FanCenter.sln` 執行。
- 控制器的改動要比較舊版行為時，可以用 `git worktree add <暫存資料夾> main` 開一份舊版，把同一個測試檔複製過去跑。做完用 `git worktree remove` 移除。

---

## 8. 未解決與待辦

- **v1.6.1 的實機觀察（開發機）**：下一次 LLM 推論時，看這幾點：
  - 熱點會不會長時間超過 92°C。
  - 3090 的兩個風扇是否一起轉（狀態有「同卡風扇同步：跟隨 …」）。
  - 模型修正量：模擬中約 8–15°C。
  - 風扇變動會不會太吵。
  - 如果修正量一直很大，表示模型在突發負載下學不到高功耗的工作點。可以考慮讓學習接受突發負載的資料（例如動態模型，或放寬準穩態偵測），或把修正量存檔。
- **v1.9.1 的溫度控制修正還要觀察**（2026-12-23 23:33 裝上；內容見〈3.〉的「溫度控制總檢查」）：
  - 閒置一天以上再跑長時間 LLM 時，3090 熱點的最高溫（模擬約 92–93°C）。
  - 下一次重新啟動後，CPU 的模型修正不應該再衝到 +25°C（重播實機資料時最高 +17°C）。
- **感測器遺失還沒處理的情況**（審查時確認，都是原本就有的）：
  - 副風扇在手動、曲線（依 SSD）、自動模式時，記憶體溫度讀不到就沒有 75°C 的強制全速，也沒有警示。
  - 筆電的兩個風扇只剩 GPU 溫度時，CPU 溫度讀不到不會有反應。
  - LHM 的某個元件每次更新都丟例外時，排在它後面的元件整輪都不會更新（記憶體模組排在最後）。
- **兩個程式同時偵測 SMBus 會讀錯模組名稱**（2026-12-23 用另一個行程唯讀測試時看到）：感測器的 Id 來自模組名稱，讀錯時設定裡的條件會對不到。只在啟動偵測時發生，溫度讀取不受影響。
- **長時間滿載時，CPU 功耗上限會來回調整**（2026-12-23 20:40–21:13，12 個以上的運算行程）：主風扇 100%、平均 88–92°C、瞬間最高 98°C，上限在 46–71 W 之間約每分鐘一次。原因是溫度一有餘裕就每 5 秒加 5 W，直到再次超標。要更平穩可以記住上次超標的功耗，恢復到略低於它。
- **CPU 的熱模型只看封裝功耗，分不出負載集中或分散**：同樣約 30 W，負載分散時約 67°C，集中在單一核心時約 83°C，所以誤差 7–8°C 是這個模型的極限，介面的可信度會顯示得很低。目前由模型修正與回授處理，主風扇實際轉速又不低於 EC 的表，影響很小。要更準就得加一個特徵（例如最高的單核心負載）。
- 開發機的 3090 熱點比核心高 24–26°C（「熱點溫差過大」）。可能是導熱膏或導熱墊的問題，要不要處理由使用者決定。
- 狀態網頁新增會變動的靜態檔時，要加進 `IndexPage.Assets`，否則經 Cloudflare 會被瀏覽器快取 4 小時。若想從根本解決，可以請使用者在 Cloudflare 把網域的 Browser Cache TTL 改成「Respect Existing Headers」（要使用者同意並自己操作）。
- README 的 X1 Pro 說明裡 SMU PM table 版本的文字比程式碼的 `KnownPmTables` 舊（開發機是 0x5D000B，程式已支援），有空時更新。
- 副風扇的選段溫度來源未確認（推測是 EC 0x05）。
- 門檻溫度、0x2F、EC 指令 0xB1／0xB2 都沒有測試過；要測必須先取得使用者同意。
- 智慧模式試用中：熱模型還在學習；閒置時副風扇 14 %，比 X1Pro-FanControl 的 30 % 安靜，記憶體接近 60 °C 才加速。
- PawnIO.Setup 的儲存庫沒有標示授權（2026-12-09 確認），建議向作者 namazso 確認轉發條件。
- 改成 .NET 10（需要使用者同意）。
- 第二台測試機的 3090 熱點與核心模型正在重新學習。運算時溫度、轉速和功耗上限一直在變，還沒學到高負載的穩態點；學到之前，負載剛開始時熱點可能短暫超過目標。
- 第二台測試機的筆電 CPU／GPU 模型擬合誤差 12–25 °C，可信度一直是 0，所以都用先驗。不是發散，原因還沒查。
- `EcProtocolTests` 用真實計時，曾經偶發失敗一次，重跑 9 次都沒有重現。
- 第二台測試機的 RTX 4070 Laptop 從 2026-12-10 11:55 重新啟動 FanCenter 後一直醒著（D0、0% 負載），沒有再進入 D3；這比各供電輸入功能早，原因還沒查（可能有別的程式在用它）。
- 各供電輸入只在 RTX 3090 FE 閒置時驗證過。6-pin、16-pin 的卡、較新的資料格式（mode 1）都沒有實機驗證，靠啟動時的加總檢查把關。
- 接頭電阻監測只有一次 8 分鐘的高負載資料（正常時 +0.1／+0.5 mΩ）。累積幾次較長的運算（數小時、不同室溫）後，看記錄檔「高負載 N 分鐘，接頭電阻變化」摘要的分布，再決定要不要調緊門檻（例如注意門檻從 3.2 mΩ 降到約 2 mΩ）。
- GitHub 上的 `release-1.2.0`、`sensor-coverage`、`thermal-model-fix`、`release-1.2.1`、`dell-ddv-and-disks`、`release-1.3.0`、`gpu-power-rails`、`release-1.4.0`、`rail-resistance-alert`、`rail-monitor-field-results` 分支都已併入 `main`，使用者要的話可以刪除。
