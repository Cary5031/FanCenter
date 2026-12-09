# FanCenter · 智慧散熱中樞

Windows 風扇與功耗管理程式：偵測主機、CPU、GPU 與筆電 EC 風扇，以百分比控制轉速，監看溫度與功耗（W），在裝置允許時調整功耗上限與效能模式。

控溫的重點是 **GPU 熱點（Hot Spot）** 與 **顯示記憶體接面溫度（Memory Junction）**。FanCenter 不是單純依溫度查表的線性曲線，而是一個會預測溫度走勢、在線學習散熱特性的控制器。

介面截圖可以用模擬硬體自動產生，不需要真實硬體（見〈圖形介面的命令列參數〉）。

---

## 下載

**[下載 FanCenter.exe（最新版）](https://github.com/Cary5031/FanCenter/releases/latest/download/FanCenter.exe)**

預先編譯好的單一執行檔（約 71 MB，Windows 10／11 x64），內含 .NET 執行環境與 PawnIO 安裝程式，下載後直接執行即可，不需安裝其他程式；啟動時會要求系統管理員權限。各版本的更新內容與 SHA-256 雜湊值見 [Releases](https://github.com/Cary5031/FanCenter/releases)。

- 本儲存庫為私有，下載前需以有存取權限的 GitHub 帳號登入。
- 執行檔沒有程式碼簽章，第一次執行時 Windows SmartScreen 可能顯示「Windows 已保護您的電腦」，按「其他資訊」→「仍要執行」即可。

---

## 功能

| 類別 | 內容 |
|---|---|
| 偵測 | 顯示卡、處理器、主機板、筆電 EC、儲存裝置的溫度、轉速、負載、時脈、功耗 |
| 風扇控制 | 自動（交還硬體）、手動固定 %、單一感測器溫度曲線、**智慧控溫** |
| 功耗 | NVIDIA 功耗上限（NVML）：不管理／固定上限／**智慧調節**；CPU 加速策略（Turbo Boost）；MSI 筆電 EC 效能模式（實驗性） |
| 安全 | 預設唯讀、當機還原記錄、硬體極限強制全速、感測器失效交還硬體、連續錯誤進入安全模式、單一控制者鎖 |
| 省電 | 休眠中的 GPU 不喚醒（GPU 喚醒保護）、慢速元件自動降頻讀取 |
| 介面 | WPF 科幻 HUD 風格：弧形儀表、預測標記、即時趨勢圖、系統匣常駐 |

### 支援的硬體來源

| 來源 | 讀取 | 控制 |
|---|---|---|
| LibreHardwareMonitor（NuGet `LibreHardwareMonitorLib` 0.9.6） | CPU、GPU、主機板 Super I/O、儲存裝置 | GPU 風扇（NVIDIA NVAPI 等）、主機板風扇 |
| NVIDIA NVML（驅動內建 `nvml.dll`） | 板卡功耗、功耗上限、降頻原因、使用率 | 功耗上限 |
| MSI 筆電 EC（BIOS ACPI-WMI，不需安裝驅動） | CPU／GPU 風扇轉速、EC 溫度、Shift 模式 | 風扇曲線與 Shift 模式（**實驗性**，需在設定開啟並重新啟動；僅限已驗證韌體 `15A1EMS1`、`15A2EMS1`、`15A3EMS1`） |
| Windows Energy Meter（RAPL） | CPU 封裝等功耗 | — |
| Windows 電源計畫 | 處理器效能提升模式 | CPU 加速策略（停用／高效率／標準／積極加速） |

> LibreHardwareMonitor 0.9.x 需要 PawnIO 驅動才能讀取 CPU 核心溫度等低階資料。FanCenter 內附 PawnIO 安裝程式（見「單一執行檔」）。沒有 PawnIO 時，CPU 溫度改用其他來源（例如 MSI EC），CPU 功耗改由 RAPL 提供。

---

## 系統需求與建置

- Windows 10／11 x64
- .NET 9 SDK（執行只需 .NET 9 Desktop Runtime）
- 系統管理員權限：`FanCenter.exe` 的 manifest 要求提升權限（啟動時出現 UAC 提示）；命令列工具未提升時會提出警告
- NVIDIA 顯示卡需要一般的顯示驅動程式（提供 NVML）

```powershell
dotnet build FanCenter.sln -c Release
dotnet test FanCenter.sln -c Release
```

建置整個方案時，輸出在：

- 圖形介面：`src\FanCenter.App\bin\x64\Release\net9.0-windows\FanCenter.exe`
- 命令列：`src\FanCenter.Cli\bin\x64\Release\net9.0-windows\fancenter.exe`

### 單一執行檔

不想自行建置時，可直接從〈下載〉取得預先編譯好的版本。自行建置：

```powershell
dotnet publish src\FanCenter.App\FanCenter.App.csproj -c Release -p:PublishProfile=SingleFile
```

輸出 `publish\win-x64\FanCenter.exe`（約 71 MB），內含 .NET 執行環境、所有相依元件與 PawnIO 驅動安裝程式，複製到其他 Windows 10／11 x64 電腦即可執行，不需另外安裝任何程式。第一次執行時，WPF 的原生元件會解壓到 `%TEMP%\.net\FanCenter\`。

**PawnIO 已內附。** PawnIO 是核心驅動程式，必須註冊為系統服務才能使用，所以無法直接從執行檔載入；FanCenter 內附官方 PawnIO 2.2.0 安裝程式，在沒有 PawnIO 的電腦上：

- 第一次啟動時詢問是否安裝；選「否」之後不再詢問。
- 設定頁「硬體來源」的 PawnIO 列顯示安裝狀態，未安裝時可按「安裝 PawnIO」。

安裝前會先比對安裝程式的 SHA-256，再以靜默模式執行；完成後提示重新啟動 FanCenter（少數情況需要重新開機）。不安裝 PawnIO 時 FanCenter 仍可執行，只是讀不到 CPU 核心溫度（改用筆電 EC 等來源）與主機板 Super I/O 風扇；NVIDIA 顯示卡、NVML 功耗上限、MSI 筆電 EC、RAPL 功耗不受影響。

PawnIO 以 GPL-2.0（含例外條款）授權，來源、版本與雜湊值記在 `src\FanCenter.App\ThirdParty\PawnIO\README.md`。公開散布含 PawnIO 的執行檔前，請先確認符合其授權條件。

唯一仍需電腦本身提供的是 NVIDIA 顯示驅動程式（提供 NVML 與 NVAPI），這是一般安裝顯示卡時就有的。

第一次啟動**不會改變任何硬體設定**：所有風扇維持「自動」（由硬體／驅動控制），功耗上限與效能模式都是「不管理」，MSI EC 控制關閉。要開始控溫，在總覽按「啟用智慧控溫」，或到風扇頁逐一設定。

---

## 介面

| 頁面 | 內容 |
|---|---|
| 總覽 | 每張 GPU 的熱點／記憶體接面／核心弧形儀表（含目標與預測標記）、板卡功耗與上限、負載；CPU 卡；所有風扇；溫度趨勢圖（2／5／10 分鐘）；智慧控溫狀態與「即時決策」（每個風扇正由哪個溫度主導、需求轉速）；警示 |
| 風扇 | 模式切換、轉速範圍（最低／噪音上限）、曲線編輯器（拖曳節點、雙擊新增、右鍵刪除）、智慧控溫條件（目標溫度、預測、穩態、模型信心）、前饋／回授分解、5 分鐘即時曲線 |
| 功耗 | 功耗上限（目前功耗、上限、可調範圍、趨勢圖）、智慧調節參數；效能模式（紫點標示硬體目前的模式，無法切換時說明原因） |
| 感測器 | 依裝置分組的全部感測器：即時值、最小／最大值、角色、來源；搜尋；「隱藏無資料」；每個裝置可單獨停止讀取 |
| 設定 | 開機自動啟動、系統匣、控制週期、環境溫度、熱模型學習、結束時還原、實驗性 MSI EC 控制、硬體來源狀態、資料夾、事件記錄 |

GPU 卡片依「FanCenter 能控制的程度」排序：有可控風扇或可調功耗上限的卡排在前面，趨勢圖也以它為準。休眠中的 GPU 收成一列說明，不顯示空白儀表。

---

## 智慧控溫

每個風扇有一組「溫度條件」（例如 GPU 熱點、記憶體接面、核心、CPU）。每個條件各自預測溫度並計算需要的轉速，最後**取需求最高的條件**決定風扇轉速，介面上會標示「主導」的是哪一個。

### 單一條件的計算

1. **訊號調理**：3 點中位數去除尖峰 → 依角色調整時間常數的 EMA 平滑 → 最小平方法估計升溫斜率，並以量化死區避免 1°C 解析度的讀值造成假斜率。
2. **熱模型（在線學習）**：以遞迴最小平方法（RLS）學習「板卡功耗、記憶體控制器負載、風扇轉速」與「溫度高於室溫多少」的穩態關係。偵測到溫度穩定時才取樣學習；樣本不足時使用依角色設定的先驗模型，並以信心值平滑過渡。
3. **預測**：結合目前斜率（短期）與模型推算的穩態溫度，預測未來數秒到數分鐘的溫度。
4. **前饋**：由模型反推「要讓溫度停在目標所需的轉速」。功耗採峰值保持＋緩慢衰減，負載一來立即反應，短暫掉功耗不會讓風扇忽快忽慢。
5. **回授**：比例項＋積分項。積分代表這個條件自己的模型殘差，並有防飽和、積分區間與趨勢閘（溫度已自行朝目標移動時不積分）。
6. **聲學限制**：依設定檔限制升／降速率與降速延遲；接手控制時不跳動（bumpless）。
7. **緊急**：溫度或預測達臨界值時直接全速。

### 為什麼特別處理記憶體接面

GDDR6X 記憶體接面溫度熱慣性大、讀值解析度粗，而且負載結束後還會「熱浸」繼續上升。因此它的預測視窗較長（約 120 秒）、比例增益較高、積分較慢，並把記憶體控制器負載納入模型。AI 推論等吃記憶體的負載，即使核心不熱，風扇也會提前為記憶體加速。

### 預設目標溫度（°C）

| 溫度 | 靜音 | 平衡 | 效能 | 臨界 | 硬體極限（任何模式都強制全速） |
|---|---|---|---|---|---|
| GPU 熱點 | 92 | 88 | 83 | 102 | 104 |
| GPU 記憶體接面 | 98 | 94 | 88 | 106 | 108 |
| GPU 核心 | 82 | 78 | 72 | 90 | 92 |
| CPU | 90 | 85 | 78 | 98 | 100 |

目標溫度可在風扇頁逐條調整；調整會記為相對於設定檔的偏移，切換設定檔時保留。

機殼風扇可開啟「依系統熱負載提高最低轉速」：GPU＋CPU 總功耗越高，最低轉速越高，先把機殼內的熱空氣排出去。

---

## 功耗控制

- **固定上限**：設定 NVIDIA 功耗上限（範圍由驅動回報，例如 RTX 3090 為 100–400 W）。
- **智慧調節**：平時維持上限；只有在這張卡的智慧控溫風扇**已到轉速上限**、溫度仍高於「目標＋餘裕」時，才依熱模型估計「風扇全速下仍能守住目標的最大功耗」並微幅下調，最低不低於設定值；溫度回落後逐步恢復。換句話說，先用風扇散熱，風扇不夠時才降功耗。
- **效能模式**：CPU 加速策略（Windows 電源計畫）與 MSI 筆電 Shift 模式。切換過後再選「不管理」會立即還原為啟動時的模式。
- 結束程式時，功耗上限與效能模式還原為啟動時的值（可在設定中關閉）。

---

## 安全設計

- **預設唯讀**：沒有設定檔時不改變任何硬體設定。
- **還原記錄**：取得風扇或功耗控制權之前，先把原始狀態寫入 `recovery.json`。程式當機或被強制結束時，下次啟動會自動還原；也可以手動執行 `fancenter restore`。
- **硬體極限**：不論手動、曲線或智慧模式，溫度達上表的硬體極限時強制全速，溫度降到極限以下 3°C 才解除。
- **感測器失效**：曲線或智慧控溫所需的溫度沒有新資料時，該風扇交還硬體控制。
- **安全模式**：控制週期連續 3 次發生錯誤時，所有風扇交還硬體 60 秒。
- **單一控制者**：以系統互斥鎖 `Global\FanCenter.HardwareControl` 確保同一時間只有一個程式（GUI 或命令列測試）控制硬體。
- **MSI EC**：寫入前備份原始風扇曲線，結束或當機後還原；只對已驗證的韌體開放寫入，而且需要在設定中手動開啟。
- **結束時**：所有風扇交還硬體控制。

---

## GPU 喚醒保護

筆電的獨立顯示卡（以及部分桌機多卡配置）在沒有程式使用時會進入 **D3 低功耗休眠**。讀取它的感測器（LibreHardwareMonitor、NVML）會把它喚醒，結果是更耗電、更熱，而且每次讀取要花數百毫秒。

FanCenter 透過 Windows 隨插即用管理員讀取裝置**快取的電源狀態**（`CM_Get_DevNode_PropertyW` + `DEVPKEY_Device_PowerData`），這個查詢不會喚醒裝置：

| 狀態 | 讀取方式 |
|---|---|
| D3 休眠 | 完全不查詢，介面顯示「休眠中 · 不喚醒」 |
| 運作中，且有 FanCenter 可控制的風扇或功耗上限 | 每個週期讀取（控制需要即時資料） |
| 運作中、只能監控，但正在使用（使用率 > 5%） | 每個週期讀取 |
| 運作中、只能監控，而且閒置 | 先等它自行保持喚醒 3 秒，再以 3 → 6 → 12 秒的間隔確認，讓它有機會回到休眠 |
| 無法得知電源狀態 | 每個週期讀取（與一般程式相同） |

在測試機（內建 RTX 4070 Laptop GPU 的 MSI 筆電，另接 RTX 3090 外接顯示卡）上，每個週期的硬體讀取時間由約 805 ms 降為約 181 ms，閒置的內建 GPU 也能維持在休眠狀態。

此外，沒有可控風扇、而且每次讀取超過 200 ms 的元件，會自動改為每 2～3 個週期讀取一次。可以用 `fancenter profile` 查看各來源與元件的讀取耗時。

**螢幕關閉時**（Windows `GUID_CONSOLE_DISPLAY_STATE` 通知），內顯等元件會進入深度省電，每次讀取都要先喚醒它，實測一次約 0.3 秒、偶爾卡住數秒。因此螢幕關閉期間，控溫用不到的元件改為每 10 秒讀取一次；控溫用到的感測器（受控風扇的轉速、溫度條件、曲線、功耗與負載來源）照常每週期讀取。螢幕一亮就立即補讀所有元件。單次讀取超過 1 秒時，日誌會記下是哪個元件以及當時的螢幕狀態（同一元件每 10 分鐘最多記一次）。

---

## 命令列工具 `fancenter.exe`

```text
list [--ids]                 列出偵測到的裝置、感測器、風扇與功耗通道（唯讀）
monitor [--seconds 30] [--interval 1]
                             即時監看溫度、功耗與風扇轉速（唯讀）
profile [--count 15] [--interval 1]
                             量測各硬體來源與元件的讀取耗時（唯讀）
simulate [--minutes 24] [--profile Balanced] [--csv 路徑]
                             在模擬硬體上比較「原廠曲線」與「智慧控溫」
simulate --trace [--every 5] [--from 秒] [--power] [--ceiling 70]
                             逐步追蹤智慧控制器的內部狀態（調校用）
fan-test <風扇Id或序號> <百分比> [--seconds 15] [--allow-low] [--enable-msi]
                             暫時設定風扇轉速，結束後自動交還硬體
power-test <通道Id或序號> <瓦數> [--seconds 15] [--allow-higher]
                             暫時設定功耗上限，結束後自動還原
restore                      還原上次異常結束留下的硬體設定
msi-dump [--full]            傾印 MSI 筆電 EC 診斷資訊（唯讀）
```

`fan-test` 與 `power-test` 會先寫入還原記錄並取得單一控制者鎖；FanCenter 圖形介面執行中時無法使用。

---

## 圖形介面的命令列參數

| 參數 | 說明 |
|---|---|
| `--minimized` | 啟動後直接縮到系統匣 |
| `--exit` | 通知執行中的 FanCenter 正常結束（交還風扇、還原功耗與 EC 設定），本身不啟動；適合遠端或排程重新啟動 |
| `--wait-pid 編號` | 先等待指定的行程結束（最多 30 秒）再啟動；安裝 PawnIO 後的重新啟動會用到 |
| `--simulate`（`--sim`） | 使用模擬硬體（RTX 3090 級 GPU、16 核 CPU、主機板與機殼風扇），不碰真實硬體 |
| `--timescale 20` | 模擬加速倍率（0.1–200） |
| `--sim-offset 秒` | 從負載腳本的某個時間點開始 |
| `--screenshot 資料夾` | 自動截圖後結束，搭配下列參數 |
| `--page overview\|fans\|power\|sensors\|settings\|all` | 要截圖的頁面 |
| `--delay 秒` | 截圖前等待的秒數（預設 6） |
| `--fan 名稱` | 風扇頁預設選取名稱包含此字串的風扇 |
| `--size 1440x900` | 視窗大小（截圖用） |

模擬的負載腳本依序為：閒置 → 遊戲（6 分鐘）→ 閒置 → AI 推論 LLM（10 分鐘，記憶體吃重）→ 閒置 → 3D 算圖（5 分鐘）。例如以 20 倍速、從腳本第 300 秒開始模擬，截取所有頁面：

```powershell
FanCenter.exe --simulate --timescale 20 --sim-offset 300 --screenshot D:\shots --page all --delay 14
```

---

## 資料位置

`%APPDATA%\FanCenter\`

| 檔案 | 內容 |
|---|---|
| `config.json` | 設定（每個風扇的模式與條件、功耗上限、效能模式、一般設定） |
| `models.json` | 學習到的熱模型（可在設定頁清除） |
| `recovery.json` | 還原記錄（控制硬體期間記下原始狀態，正常結束後清除） |
| `logs\fancenter-yyyyMMdd.log` | 事件記錄 |

---

## 專案結構

```text
src/
  FanCenter.Core/          核心程式庫
    Hardware/              硬體來源：Lhm、Nvidia（NVML）、Msi（EC／WMI）、Windows（RAPL、電源計畫、PnP 電源狀態）、Simulation
    Control/               訊號調理、智慧控制器、熱模型、各溫度角色的調校參數
    Engine/                控制引擎（單一控制執行緒）、快照、還原記錄、控制者鎖
    Config/ Model/ Diagnostics/
  FanCenter.App/           WPF 圖形介面（Views、ViewModels、自繪控制項、HUD 主題）
  FanCenter.Cli/           命令列工具 fancenter.exe
tests/FanCenter.Tests/     單元與閉迴路模擬測試（xUnit）
tools/make-icon.ps1        產生程式圖示
```

所有硬體存取都在控制引擎的單一執行緒進行；介面只讀取不可變的快照，設定變更以命令排入引擎佇列。

---

## 已知限制

- 主機板風扇控制依賴 LibreHardwareMonitor 對該主機板 Super I/O 晶片的支援，以及 PawnIO 驅動。
- MSI EC 控制是實驗性功能，只對已驗證的韌體開放；請勿同時使用 MSI Center 調整風扇。
- 筆電 EC 回報的「風扇工作週期」其實是該風扇曲線依自身溫度算出的需求；與實際轉速矛盾時（例如獨顯休眠、GPU 曲線需求 0% 但風扇仍隨 CPU 運轉），FanCenter 只顯示轉速。
- 智慧控溫需要一段時間（數分鐘的穩定負載）才能學到可信的熱模型；在那之前使用先驗模型，介面會顯示「先驗模型」或「模型學習中」。

---

## 參考資料

- LibreHardwareMonitorLib：<https://www.nuget.org/packages/LibreHardwareMonitorLib>
- Linux `msi-wmi-platform` 驅動文件（MSI WMI 平台介面）：<https://docs.kernel.org/wmi/devices/msi-wmi-platform.html>
- msi-wmi-platform 風扇曲線與效能模式修補討論：<https://lkml.indiana.edu/hypermail/linux/kernel/2505.2/02237.html>、<https://patchew.org/linux/20250511204427.327558-5-lkml@antheas.dev/mbox>
- msi-ec（MSI 筆電 EC 位址配置）：<https://github.com/BeardOverflow/msi-ec>
- PawnIO 與 LibreHardwareMonitor 的低階存取討論：<https://github.com/irusanov/ZenTimings/discussions/90>
