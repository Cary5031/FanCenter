# FanCenter · 智慧散熱中樞

Windows 風扇與功耗管理程式：偵測主機、CPU、GPU 與筆電 EC 風扇，以百分比控制轉速，監看溫度與功耗（W），在裝置允許時調整功耗上限與效能模式。

控溫的重點是 **GPU 熱點（Hot Spot）** 與 **顯示記憶體接面溫度（Memory Junction）**。FanCenter 不是單純依溫度查表的線性曲線，而是一個會預測溫度走勢、在線學習散熱特性的控制器。

實機測試過的平台：

- **Minisforum AI X1 Pro**（Ryzen AI 9 HX 370）：EC 主風扇與副風扇、CPU 功耗上限（Ryzen SMU）、DDR5 記憶體模組溫度與過熱保護、NVMe 健康資訊、內顯與 NPU 讀數，見〈Minisforum AI X1 Pro〉。
- **MSI Prestige 16 AI Studio 筆電**（RTX 4070 Laptop GPU）＋經 Thunderbolt 外接的 **RTX 3090 Founders Edition**：筆電 EC 風扇與 Shift 模式（實驗性）、筆電雙風扇同步、休眠中的獨顯不喚醒（見〈GPU 喚醒保護〉）；3090 的風扇與功耗上限、各供電輸入（PCIe 插槽、兩個 8-pin）的功耗、電流與電壓，以及 8-pin 接頭電阻變大的警示（見〈顯示卡供電接頭監測〉）。
- **Dell OptiPlex Micro 7010**：經 BIOS 的 DDV 介面讀取風扇轉速（只能監看，不控制）。

介面截圖可以用模擬硬體自動產生，不需要真實硬體（見〈圖形介面的命令列參數〉）。

---

## 下載

**[下載 FanCenter.exe（最新版）](https://github.com/Cary5031/FanCenter/releases/latest/download/FanCenter.exe)**

預先編譯好的單一執行檔（約 71 MB，Windows 10／11 x64），內含 .NET 執行環境與 PawnIO 安裝程式，下載後直接執行即可，不需安裝其他程式；啟動時會要求系統管理員權限。各版本的更新內容與 SHA-256 雜湊值見 [Releases](https://github.com/Cary5031/FanCenter/releases)。

執行檔沒有程式碼簽章，第一次執行時 Windows SmartScreen 可能顯示「Windows 已保護您的電腦」，按「其他資訊」→「仍要執行」即可。

要從外部查看主機狀態的話，Releases 另外附有狀態網頁服務 `FanCenter.Web-<版本>.zip`，見〈[狀態網頁](#狀態網頁從外部查看主機狀態)〉。

---

## 功能

| 類別 | 內容 |
|---|---|
| 偵測 | 顯示卡、處理器、主機板、筆電 EC、記憶體模組、儲存裝置的溫度、轉速、負載、時脈、功耗；NVMe 健康資訊；NVIDIA 顯示卡各供電輸入（PCIe 插槽、8-pin 等）的功耗、電流與電壓；電池、網路、系統記憶體用量、ACPI 熱區；Dell 桌機的風扇轉速；USB 連接的 UPS 的電壓與負載；外接顯示卡電源的輸出與 12V 電壓（推算） |
| 風扇控制 | 自動（交還硬體）、手動固定 %、單一感測器溫度曲線、**智慧控溫**；筆電 CPU／GPU 風扇**雙風扇同步**；同一張顯示卡的風扇自動同步；只能讀取的風扇（例如 Dell 桌機）顯示為「僅監控」 |
| 功耗 | NVIDIA 功耗上限（NVML）與 Ryzen AI 300 CPU 功耗上限（SMU）：不管理／固定上限／**智慧調節**；CPU 加速策略（Turbo Boost）；MSI 筆電 EC 效能模式（實驗性） |
| 安全 | 預設唯讀、當機還原記錄、硬體極限強制全速、記憶體過熱保護、感測器失效交還硬體、連續錯誤進入安全模式、單一控制者鎖；**顯示卡供電接頭監測**（某一路 8-pin 電阻變大時警示並跳出系統匣通知） |
| 省電 | 休眠中的 GPU 不喚醒（GPU 喚醒保護）、慢速元件自動降頻讀取 |
| 介面 | WPF 科幻 HUD 風格：弧形儀表、預測標記、即時趨勢圖、系統匣常駐 |
| 遠端查看 | 唯讀的**狀態網頁**（Windows 服務，金鑰登入），可透過 Cloudflare Tunnel 從外部查看溫度、風扇、功耗與 24 小時趨勢（見[狀態網頁](#狀態網頁從外部查看主機狀態)） |

### 支援的硬體來源

| 來源 | 讀取 | 控制 |
|---|---|---|
| LibreHardwareMonitor（NuGet `LibreHardwareMonitorLib` 0.9.6） | CPU、GPU、主機板 Super I/O、記憶體模組（DDR5 SPD 溫度）、系統記憶體用量、電池、實體網路卡 | GPU 風扇（NVIDIA NVAPI 等）、主機板風扇 |
| NVIDIA NVML（驅動內建 `nvml.dll`） | 板卡功耗、功耗上限、降頻原因、顯示記憶體用量、使用率 | 功耗上限 |
| NVIDIA NVAPI（驅動內建 `nvapi64.dll`，未公開查詢） | 各供電輸入（PCIe 插槽、6／8／16-pin）的功耗、電流與電壓；以此監測各路線材接頭的電阻變化 | — |
| MSI 筆電 EC（BIOS ACPI-WMI，不需安裝驅動） | CPU／GPU 風扇轉速、EC 溫度、Shift 模式 | 風扇曲線與 Shift 模式（**實驗性**，需在設定開啟並重新啟動；僅限已驗證韌體 `15A1EMS1`、`15A2EMS1`、`15A3EMS1`） |
| Minisforum EC（AI X1 Pro，經 PawnIO） | CPU 與主機板溫度、主風扇／副風扇轉速表（%） | 主風扇（只能調高）、副風扇（記憶體／SSD）；僅限主機板 F8BAC、BIOS 1.08 的已知配置 |
| Dell BIOS DDV（ACPI-WMI，不需安裝驅動） | 風扇轉速（RPM） | —（DDV 只能讀取，風扇顯示為「僅監控」） |
| Ryzen SMU（Ryzen AI 300 Strix Point，經 PawnIO） | STAPM／PPT Fast／PPT Slow 功耗上限 | CPU 功耗上限 15–75 W |
| AMD 顯示驅動（ADL PMLog） | 內顯 GFX 溫度、ASIC 功耗、NPU 使用率與時脈、VCN 時脈 | — |
| Windows 儲存裝置（唯讀 IOCTL） | SSD 溫度（NVMe 複合溫度、各感測器、警告／臨界門檻）、健康（剩餘壽命、備用空間、嚴重警告）、讀寫速度、使用率；讀不到溫度的磁碟（含 USB 外接碟）也列出，只顯示使用率、讀寫速度與已用空間 | — |
| Windows Energy Meter（RAPL） | CPU 封裝等功耗 | — |
| ACPI 熱區（Windows「Thermal Zone Information」計數器） | 主機板韌體回報的熱區溫度 | — |
| UPS（USB HID 電源裝置，不需安裝廠商軟體） | 負載（%、W）、輸入／輸出／電池電壓、電量、預估可撐時間、市電或電池供電、改用電池的電壓範圍、過載、升降壓；停電與電壓異常紀錄 | — |
| 外接電源（由 NVIDIA 顯示卡的各供電輸入推算，要在設定開啟） | 12V 輸出功率、占額定的百分比、電壓、電流；也插在 UPS 上時，估算主機與其他設備的用電 | — |
| Windows 電源計畫 | 處理器效能提升模式 | CPU 加速策略（停用／高效率／標準／積極加速） |

> LibreHardwareMonitor 0.9.x 需要 PawnIO 驅動才能讀取 CPU 核心溫度等低階資料，Minisforum EC 與 Ryzen SMU 也經 PawnIO 存取。FanCenter 內附 PawnIO 安裝程式（見「單一執行檔」）。沒有 PawnIO 時，CPU 溫度改用其他來源（例如 MSI EC），CPU 功耗改由 RAPL 提供。
>
> 儲存裝置不經 LibreHardwareMonitor：它的 DiskInfoToolkit 列舉磁碟時偶爾會讓整個行程當掉（`AccessViolationException`，無法攔截），對常駐的風扇控制程式風險太大，所以改用 Windows 的唯讀查詢。
>
> 系統記憶體用量、電池、網路與 ACPI 熱區只供顯示，不設定控溫角色。網路只列實體網路卡（排除藍牙與 QoS／WFP 篩選器、Wi-Fi Direct 等虛擬介面），不列虛擬記憶體。NVIDIA 顯示卡的顯示記憶體總量／已用／可用改由 NVML 依 PCI 位址逐卡讀取：LibreHardwareMonitor 在多張 NVIDIA 卡時會把第一張卡的數值套到每一張。總覽與狀態網頁的顯示卡卡片顯示「顯示記憶體」（專用記憶體的已用／總量：NVIDIA 用 NVML，AMD／Intel 用驅動回報的 GPU Memory，內建顯示晶片就是 BIOS 從系統記憶體劃出的固定區域）與「共用記憶體」（從系統記憶體借用的部分，Windows 的 D3D 統計，和工作管理員相同；NVIDIA 卡沒有回報上限，所以不畫橫條）。
>
> NVIDIA 顯示卡各供電輸入的讀數只供顯示：NVIDIA 沒有公開這項資料，FanCenter 用驅動未公開的電源政策查詢讀取（做法參考 LibreHardwareMonitor 的 PR #2594），在 RTX 3090 Founders Edition 上驗證過。電壓由功耗除以電流推算。啟動時會先讀一次，各路加總要和板卡總功耗一致才顯示；驅動不支援或對不上時就不顯示，其他功能不受影響。休眠中的顯示卡不會為了這項讀數被喚醒。

---

## 系統需求與建置

- Windows 10／11 x64
- .NET 9 SDK（執行只需 .NET 9 Desktop Runtime）
- 系統管理員權限：`FanCenter.exe` 的 manifest 要求提升權限（啟動時出現 UAC 提示）；命令列工具未提升時會提出警告
- NVIDIA 顯示卡需要一般的顯示驅動程式（提供 NVML 與 NVAPI）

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

第一次啟動**不會改變任何硬體設定**：所有風扇維持「自動」（由硬體／驅動控制），功耗上限與效能模式都是「不管理」，MSI EC 控制關閉。唯一的例外是記憶體過熱保護：負責記憶體的風扇（AI X1 Pro 的副風扇）在記憶體模組達 75°C 時會暫時全速（見〈記憶體溫度保護〉）。要開始控溫，在總覽按「啟用智慧控溫」，或到風扇頁逐一設定。

---

## 介面

| 頁面 | 內容 |
|---|---|
| 總覽 | 每張 GPU 的熱點／記憶體接面／核心弧形儀表（含目標與預測標記）、板卡功耗與上限、負載、顯示記憶體（已用／總量）與共用記憶體；CPU 卡；所有風扇；「記憶體・儲存」卡（每條記憶體模組與每顆 SSD 的溫度、負責的風扇、記憶體使用量、SSD 讀寫）；UPS 卡（負載與輸入、輸出、電池電壓）；外接電源卡（負載、12V 電壓與電流）；溫度趨勢圖（2／5／10 分鐘，含記憶體）；智慧控溫狀態與「即時決策」（每個風扇正由哪個溫度主導、需求轉速）；警示 |
| 風扇 | 模式切換、轉速範圍（最低／噪音上限）、曲線編輯器（拖曳節點、雙擊新增、右鍵刪除）、智慧控溫條件（目標溫度、預測、穩態、模型信心）、前饋／回授分解、雙風扇同步（筆電）、5 分鐘即時曲線；只能讀取的風扇顯示「僅監控」與原因 |
| 功耗 | 功耗上限（目前功耗、上限、可調範圍、趨勢圖）、智慧調節參數；效能模式（紫點標示硬體目前的模式，無法切換時說明原因） |
| 感測器 | 依裝置分組的全部感測器：即時值、最小／最大值（可重設）、角色、來源；搜尋；「隱藏無資料」；每個裝置可單獨停止讀取 |
| 設定 | 開機自動啟動、系統匣、控制週期、環境溫度、熱模型學習、結束時還原、實驗性 MSI EC 控制、Minisforum EC 與 Ryzen SMU 控制開關、外接顯示卡的電源（額定瓦數、是否插在 UPS 上）、硬體來源狀態、顯示卡供電接頭（學習狀態、重設電阻基準）、資料夾、事件記錄 |

GPU 卡片依「FanCenter 能控制的程度」排序：有可控風扇或可調功耗上限的卡排在前面，趨勢圖也以它為準。休眠中的 GPU 收成一列說明，不顯示空白儀表。

---

## 智慧控溫

每個風扇有一組「溫度條件」（例如 GPU 熱點、記憶體接面、核心、CPU）。每個條件各自預測溫度並計算需要的轉速，最後**取需求最高的條件**決定風扇轉速，介面上會標示「主導」的是哪一個。

### 單一條件的計算

1. **訊號調理**：3 點中位數去除尖峰 → 依角色調整時間常數的 EMA 平滑 → 最小平方法估計升溫斜率，並以量化死區避免 1°C 解析度的讀值造成假斜率。
2. **熱模型（在線學習）**：以遞迴最小平方法（RLS）學習「板卡功耗、記憶體控制器負載、風扇轉速」與「溫度高於室溫多少」的穩態關係。偵測到溫度穩定時才取樣學習；樣本不足時使用依角色設定的先驗模型，並以信心值平滑過渡；學到的模型誤差變大時，只有先驗在同一批資料上比較準才退回先驗。每筆資料只更新它自己的工作點，長時間閒置不會抹掉高負載時學到的特性。熱點與核心的熱主要來自功耗，記憶體負載的係數限制在功耗係數的 −1.5～0.25 倍，避免把熱錯歸給記憶體；學到的參數發散時自動重設回先驗。
3. **模型修正（實測優先）**：模型只用準穩態資料學習，而 LLM 推論這類一陣一陣的負載永遠算不上準穩態，學到的模型推到高功耗時可能太樂觀（實例：外接的 RTX 3090，模型預測熱點 76–80°C、可信度 100%，實際衝到 92°C 以上還在升）。溫度已在目標 15°C 以內、高於「模型預期＋修正」而且持續上升 3 秒以上時，把兩者的差（10 秒平滑）加到模型上：前饋與預測都改用修正後的模型，溫度預測對模型的採信也依修正量打折（修正達 12°C 時完全改看溫度趨勢）。風扇剛加速、功耗剛下降或剛開始控制時，溫度還沒反映的部分會先扣除，不會把熱慣性誤判成模型錯誤。溫度穩定、而且比修正後的預測低 2°C 以上時，修正才慢慢減少（每秒 0.02°C）；負載結束後修正保留，下一次負載直接用上。修正量顯示在風扇頁、總覽的決策卡與狀態網頁（「模型修正 +x°C」）。
4. **預測**：結合目前斜率（短期）與模型推算的穩態溫度，預測未來數秒到數分鐘的溫度。溫度已在目標 2°C 以內、而且沒有在下降時，預測不低於目前溫度——模型說「等一下就會降溫」、溫度卻沒降，就不讓模型把轉速往下拉。
5. **前饋**：由模型反推「要讓溫度停在目標所需的轉速」。功耗採峰值保持＋緩慢衰減，負載一來立即反應，短暫掉功耗不會讓風扇忽快忽慢。記憶體負載只有記憶體接面條件採峰值保持；熱點與核心用即時值，LLM 推論一陣一陣的記憶體負載不會讓前饋暴衝。
6. **回授**：比例項＋積分項。積分代表這個條件自己的模型殘差，並有防飽和、積分區間與趨勢閘（溫度已自行朝目標移動時不積分）。切換模式、暫停控制或睡眠喚醒後，從新的讀值重新開始，不和之前的溫度連在一起。
7. **聲學限制**：依設定檔限制升／降速率與降速延遲；接手控制時不跳動（bumpless）。
8. **緊急**：溫度或預測達臨界值時直接全速。

### 為什麼特別處理記憶體接面

GDDR6X 記憶體接面溫度熱慣性大、讀值解析度粗，而且負載結束後還會「熱浸」繼續上升。因此它的預測視窗較長（約 120 秒）、比例增益較高、積分較慢，並把記憶體控制器負載納入模型。AI 推論等吃記憶體的負載，即使核心不熱，風扇也會提前為記憶體加速。

### 預設目標溫度（°C）

| 溫度 | 靜音 | 平衡 | 效能 | 臨界 | 硬體極限（任何模式都強制全速） |
|---|---|---|---|---|---|
| GPU 熱點 | 92 | 88 | 83 | 102 | 104 |
| GPU 記憶體接面 | 98 | 94 | 88 | 106 | 108 |
| GPU 核心 | 82 | 78 | 72 | 90 | 92 |
| CPU | 90 | 85 | 78 | 98 | 100 |
| 記憶體模組（DDR5 SPD） | 65 | 60 | 55 | 72 | 75 |
| SSD | 75 | 70 | 65 | 82 | — |

目標溫度可在風扇頁逐條調整；調整會記為相對於設定檔的偏移，切換設定檔時保留。

記憶體模組與 SSD 的條件只會出現在宣告「負責記憶體／SSD」的風扇（AI X1 Pro 的副風扇）。記憶體模組的硬體極限對這種風扇在「自動」模式也有效，見〈記憶體溫度保護〉；SSD 沒有強制全速的極限（NVMe 會自行降速），只在超過磁碟回報的警告溫度時發出警示。

機殼風扇可開啟「依系統熱負載提高最低轉速」：GPU＋CPU 總功耗越高，最低轉速越高，先把機殼內的熱空氣排出去。

### 雙風扇同步（筆電）

筆電的 CPU 與 GPU 風扇吹的是同一組熱導管與散熱鰭片，任一邊過熱時兩個風扇一起轉，比只靠一個風扇拚全速更有效。

- **觸發**：CPU 或 GPU 任一溫度持續超過門檻 3 秒（預設都是 85°C；GPU 取風扇監看的 GPU 溫度中最高者，通常是熱點）。
- **同步**：較慢的風扇跟上較快的風扇，兩個風扇以相同轉速運轉。跟隨的是對方「自己算出的需求」，多出來的風量讓溫度下降後，兩個風扇會一起降速，不會互相鎖在高轉速。
- **解除**：CPU 與 GPU 都持續 15 秒低於門檻 −5°C（筆電 EC 的 CPU 溫度跳動大，避免反覆開關）。
- **範圍**：只影響手動、曲線與智慧控溫模式的風扇（自動模式的風扇仍由 EC 控制）；同步只會提高轉速，也不超過各風扇的最高轉速。智慧控溫的風扇在跟隨期間不累積「低於目標」的積分，同步解除後不會轉速不足。

在風扇頁選取筆電的 CPU 或 GPU 風扇即可開關同步、調整門檻；兩個風扇共用同一份設定。同步啟動與解除都會記錄在事件記錄中。

### 同卡風扇同步（獨立顯示卡）

同一張顯示卡的多個風扇吹的是同一片散熱器，各自的模型與積分卻可能學出不同的需求（實例：RTX 3090 的一個風扇 90% 以上、另一個停在 40–60%，熱點因此壓不下來）。同一張卡有兩個以上的風扇都在智慧控溫時，一律同步，不需設定：

- 每個風扇的最低轉速拉到同卡其他風扇自己算出的需求，以較高的那個一起運轉；跟隨的是對方「自己的」需求，溫度下降後會一起降速，不會互相鎖在高轉速。
- 跟隨中的風扇狀態顯示「同卡風扇同步：跟隨 …」；手動、曲線與自動模式的風扇不參與，使用者指定的轉速不會被改掉。
- 跟隨其他風扇到達上限也算「飽和」：同一張卡的風扇一起到頂時，智慧功耗調節才看得到「全部風扇都飽和」；「風扇已達上限仍高於目標」的提醒只由帶頭的風扇發出。

---

## 功耗控制

- **固定上限**：設定 NVIDIA 功耗上限（範圍由驅動回報，例如 RTX 3090 為 100–400 W），或 Ryzen AI 300 的 CPU 功耗上限（15–75 W）。
- **智慧調節**：平時維持上限；只有在負責這個裝置（這張 GPU，或 CPU）的智慧控溫風扇**已到轉速上限**、溫度仍高於「目標＋餘裕」時，才依熱模型估計「風扇全速下仍能守住目標的最大功耗」並微幅下調，最低不低於設定值；溫度回落後逐步恢復。換句話說，先用風扇散熱，風扇不夠時才降功耗。風扇不一定掛在同一個裝置上：AI X1 Pro 的 CPU 由主機板 EC 的主風扇負責，調節照樣以它為準。
- **CPU 功耗上限（Ryzen SMU）**：CPU 有 STAPM（長時間平均）、PPT Fast（瞬間）、PPT Slow（短時間平均）三個上限，介面上合成一個瓦數：等於原本三者的最大值時就是原值；低於它時每個上限取 min(原值, 設定值)，只往下壓；高於它時三個都設成設定值（與 UXTU、RyzenAdj 相同）。SMU 的設定不會保存，睡眠喚醒或重開機後回到 BIOS 的值，FanCenter 發現不符會自動重設；交還時還原三個各自的原值。
- **效能模式**：CPU 加速策略（Windows 電源計畫）與 MSI 筆電 Shift 模式。切換過後再選「不管理」會立即還原為啟動時的模式。
- 結束程式時，功耗上限與效能模式還原為啟動時的值（可在設定中關閉）。

---

## Minisforum AI X1 Pro

在 AI X1 Pro（主機板 F8BAC、BIOS 1.08）上，FanCenter 另外使用下列來源。EC 與 SMU 經 PawnIO 存取，與 LibreHardwareMonitor、HWiNFO 等工具共用 `Global\Access_EC`、`Global\Access_PCI` 互斥鎖。

| 項目 | 來源 | 說明 |
|---|---|---|
| 主風扇（CPU） | EC 主風扇表（8 段，EC 依 CPU 溫度選段） | 只能調高：FanCenter 的指令是「保底」，每段取 max(BIOS 預設, 保底)，高溫時 EC 仍照自己的表往上加，程式當掉時風扇照樣跟著 CPU 溫度走。BIOS 預設 96°C 以上也只到 51% |
| 副風扇（記憶體／SSD） | EC 副風扇表（4 段） | EC 選段用的不是記憶體溫度，所以 FanCenter 把四段寫成同一個值（14–100%） |
| 風扇轉速 | EC 轉速表 | EC 沒有轉速計，介面只顯示轉速表的百分比 |
| CPU 功耗上限 | Ryzen SMU（Strix Point，PM table 0x5D0009） | STAPM／Fast／Slow，15–75 W（見〈功耗控制〉） |
| 記憶體模組溫度 | LibreHardwareMonitor（DDR5 SODIMM 的 SPD 溫度感測器） | 每條模組一個讀值；LHM 在背景偵測，啟動後幾秒才出現 |
| SSD | Windows 儲存裝置 | 複合溫度、警告／臨界門檻、健康與讀寫速度 |
| 內顯與 NPU | AMD 顯示驅動（ADL） | GFX 溫度、ASIC 功耗、NPU 使用率與時脈、VCN 時脈（只供顯示，不加進控溫條件） |

### 記憶體溫度保護

DDR5 SODIMM 約 81–85°C 會自行降頻，記憶體頻寬（以及 LLM 的解碼速度）大約減半。AI X1 Pro 的副風扇負責吹記憶體與 SSD，但原廠的副風扇表不看記憶體溫度，所以 FanCenter 加了幾層保護：

1. **智慧控溫的預設條件**：副風扇的條件是每一條記憶體模組（平衡設定檔目標 60°C，並以 CPU 封裝功耗做前饋：記憶體就在 CPU 旁邊，功耗一上來就先加速）與每一顆 SSD（目標 70°C）。啟動後才偵測到的模組會自動補進還沒改過的預設條件；使用者改過的條件不會被覆蓋。
2. **自動模式也有極限保護**：任何一條記憶體模組達 75°C，副風扇即使在「自動」也會暫時全速，降到 72°C 以下才交還 BIOS 的表。
3. **讀不到溫度時**：智慧控溫用到的記憶體／SSD 溫度沒有新資料時，副風扇維持 60%，不交還 BIOS 的表。
4. **警示**：75°C 顯示「記憶體溫度偏高」，80°C 顯示「記憶體即將過熱降頻」，並依副風扇目前的模式提出建議。
5. **總覽**：「記憶體・儲存」卡與溫度趨勢圖。

要讓副風扇依記憶體溫度自動調速，在總覽按「啟用智慧控溫」，或到風扇頁選「副風扇（記憶體／SSD）」→「智慧控溫」。

### 與 X1Pro-FanControl 共存

X1Pro-FanControl 執行時持有 `Global\X1Pro-FanControl` 互斥鎖，FanCenter 看到這個鎖就只監看，EC 風扇與 CPU 功耗上限都不寫。反過來，FanCenter 改寫這些設定期間也持有同一個鎖，X1Pro-FanControl 這段期間不會啟動；全部交還後才放開。要改由 FanCenter 控制，先結束 X1Pro-FanControl（或停用它的登入工作排程）。

### 安全措施

- EC 只改兩張表的轉速位元組；門檻溫度、0x2F 與 OEM 指令都不寫。門檻溫度同時當作「簽章」：和已知的 BIOS 1.08 配置不同（BIOS 改版，或 BIOS 的 FAN Mode 改過）就拒絕寫入，只顯示讀數。
- 每次寫入後讀回確認；其他程式或睡眠喚醒改掉轉速表時重新套用，並發出警示。
- Windows 自己的 ACPI EC 驅動不使用共用的互斥鎖，偶爾會和 FanCenter 的 EC 交易交錯（實測約每幾百次讀取一次）：單一位置的交易逾時就整個重來（最多 3 次），判定轉速表被改掉之前先重讀確認。門檻溫度只在每分鐘、睡眠喚醒後與重新套用前確認，以減少 EC 存取量；結束時事件記錄會寫下這次重試了幾次。
- 交還控制或結束程式時寫回 BIOS 預設轉速表（X1Pro-FanControl 執行中時不寫）。
- SMU 只送 0x14／0x15／0x16 三個驗證過的指令；PM table 版本不是 0x5D0009 時不讀也不寫。修改前把原本的三個上限寫進 `recovery.json`。
- 兩項控制都可以在「設定 › 進階」關閉（重新啟動後生效），關閉後只顯示讀數。

`fancenter x1pro-dump` 可以唯讀傾印主機板與 BIOS 版本、EC 溫度、兩張風扇表與簽章、SMU 的 PM table 版本與三個上限，方便確認狀態。

---

## 安全設計

- **預設唯讀**：沒有設定檔時不改變任何硬體設定。
- **還原記錄**：取得風扇或功耗控制權之前，先把原始狀態寫入 `recovery.json`。程式當機或被強制結束時，下次啟動會自動還原；也可以手動執行 `fancenter restore`。
- **硬體極限**：不論手動、曲線或智慧模式，溫度達上表的硬體極限時強制全速，溫度降到極限以下 3°C 才解除。
- **感測器失效**：短暫漏讀時沿用最後的讀值（最多 5 秒）。曲線或智慧控溫所需的溫度都沒有新資料時，該風扇交還硬體控制。
- **只有一部分溫度讀不到**（智慧控溫）：其他溫度照常控制，但風扇有最低轉速，並顯示警示。顯示卡的熱點或記憶體溫度讀不到約 15 秒後，有負載就至少 70%，而且不低於那個溫度最後一次需要的轉速（不超過設定的最高轉速；已到臨界時為全速）；智慧功耗調節在這段期間不會把降低的功耗上限調回去。讀值連續正常 30 秒後解除。
- **安全模式**：控制週期連續 3 次發生錯誤時，所有風扇交還硬體 60 秒。
- **單一控制者**：以系統互斥鎖 `Global\FanCenter.HardwareControl` 確保同一時間只有一個程式（GUI 或命令列測試）控制硬體。
- **MSI EC**：寫入前備份原始風扇曲線，結束或當機後還原；只對已驗證的韌體開放寫入，而且需要在設定中手動開啟。
- **Minisforum EC／Ryzen SMU**：見〈Minisforum AI X1 Pro〉的安全措施。
- **記憶體過熱保護**：負責記憶體的風扇在記憶體模組達 75°C 時，即使在「自動」也暫時全速；智慧控溫讀不到它需要的溫度時維持安全轉速（AI X1 Pro 副風扇為 60%），不交還原廠表；只有記憶體溫度讀不到、SSD 還正常，或啟動後一直偵測不到記憶體模組時，也至少維持這個轉速，而且不低於那個溫度最後一次需要的轉速。
- **顯示卡供電接頭**：某一路線材接頭的電阻明顯變大時警示並跳出系統匣通知（見下一節）。只提醒，不會自動調低功耗上限。
- **結束時**：所有風扇交還硬體控制。

---

## 顯示卡供電接頭監測

顯示卡上沒有電源接頭的溫度感測器（RTX 3090 Founders Edition 只回報核心、熱點、顯示記憶體接面三個溫度）。接頭鬆脫、氧化或燒熔時，那一路的電阻會變大：負載下電壓掉得比平常多，接頭也跟著發熱（多出來的發熱 ＝ 電流² × 多出來的電阻）。FanCenter 用各供電輸入的電流與電壓間接監測，只讀取，不寫入任何硬體設定。

1. **學習基準**：記下各路電壓隨電流下降的關係。每個取樣先把各路電壓減去平均，電源本身的電壓變動會消掉，不會被誤判。每一路線材接頭都要有低負載（電流低於額定的 40%）與高負載（達額定的 60%，8-pin 約 90 W）的資料各 3 分鐘以上才學會，進度顯示在感測器頁與設定頁。學會之後基準固定不變，存在 `power-rails.json`，重新啟動後沿用。
2. **比對**：之後每次高負載（這一路電流達額定一半），用基準預測各路電壓；量到的比預測低多少，就是多出來的壓降，換算成感測器頁的「8-pin #1 電阻變化」（mΩ）。只看得到各路之間的差異，所以每一路都和「多出來的壓降最小的另一路」比較：只有一路變差時，其他路約為 0；兩條線材一起變差時，以 PCIe 插槽為參考。取最近 120 筆的中位數，單一突波不會造成誤判。
3. **警示**：以這一路的額定電流估算多出來的發熱。

| 等級 | 條件（暫定） | 8-pin（額定 12.5 A）約等於 |
|---|---|---|
| 注意：「顯示卡供電接頭電阻變大」 | 多發熱 ≥ 0.5 W | 電阻多 3.2 mΩ |
| 警告：「顯示卡供電接頭可能過熱」 | 多發熱 ≥ 1.5 W | 電阻多 9.6 mΩ |

- 另外要求實際多出來的壓降至少 15 mV，遠大於量測雜訊（約 1.5 mV）。回到較低等級要低於門檻的 80%。
- 警示出現在總覽，同時跳出系統匣通知；升級（注意 → 警告）時再通知一次。
- 門檻是依物理估算的暫定值：健康的 8-pin 在 12.5 A 時，12 V 那三根針腳加起來約發熱 0.1–0.2 W，多 0.5 W 已經是好幾倍。每次高負載結束時，記錄檔會寫一行各路電阻變化的摘要，之後用實際資料調整。
- 換過或重新插拔電源線、重新安裝顯示卡之後，請到設定頁「顯示卡供電接頭」按「重設電阻基準」。
- 命令列工具只讀取常駐版學到的基準，不會寫入。

---

## GPU 喚醒保護

筆電的獨立顯示卡（以及部分桌機多卡配置）在沒有程式使用時會進入 **D3 低功耗休眠**。讀取它的感測器（LibreHardwareMonitor、NVML、NVAPI）會把它喚醒，結果是更耗電、更熱，而且每次讀取要花數百毫秒。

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
x1pro-dump                   傾印 Minisforum AI X1 Pro 的 EC 風扇表、溫度與 CPU 功耗上限（唯讀）
```

`monitor` 在 AI X1 Pro 上另外顯示 EC 主風扇／副風扇的轉速表（%）、各記憶體模組與 SSD 的溫度。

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

## 狀態網頁（從外部查看主機狀態）

FanCenter 可以把目前狀態交給另一個唯讀的網頁服務 `FanCenter.Web`，再搭配 Cloudflare Tunnel 等反向代理，就能從外面用瀏覽器查看溫度、風扇、功耗與電壓。網頁只能看，不能改任何設定，也碰不到硬體。

```text
瀏覽器 ─HTTPS→ Cloudflare ─Tunnel→ cloudflared ─→ 127.0.0.1:8766  FanCenter.Web（Windows 服務，LocalService 身分）
                                                       │ 每 2 秒讀一次
                                                       ▼
                                              127.0.0.1:8765  FanCenter 本機狀態 API（唯讀）
```

### 1. 開啟 FanCenter 的本機狀態 API

設定頁 →「一般」→「提供本機狀態 API（給狀態網頁使用）」，預設關閉。開啟後 FanCenter 在 `http://127.0.0.1:8765/api/status` 以 JSON 提供目前狀態：只綁定本機、只接受 GET／HEAD，Host 標頭不是 `127.0.0.1` 或 `localhost` 一律拒絕（421）。連接埠可以改 `config.json` 的 `StatusApiPort`。

### 2. 安裝網頁服務

需要 [.NET 9 ASP.NET Core Runtime](https://dotnet.microsoft.com/download/dotnet/9.0)（x64）。

**用預先編譯的檔案**：從 [Releases](https://github.com/Cary5031/FanCenter/releases/latest) 下載 `FanCenter.Web-<版本>.zip`，解壓縮後在那個資料夾以系統管理員身分執行：

```powershell
Get-ChildItem -Recurse | Unblock-File     # 解除「從網際網路下載」的標記
powershell -ExecutionPolicy Bypass -File .\install-web.ps1    # 可加 -Port 8766；Windows PowerShell 5.1 或 pwsh 都可以
```

**從原始碼**：以系統管理員身分執行：

```powershell
dotnet publish src\FanCenter.Web -c Release -o publish\web
pwsh -File tools\install-web.ps1
```

安裝腳本會：

1. 把程式複製到 `C:\Program Files\FanCenter\Web\`。
2. 建立服務 `FanCenterWeb`（顯示名稱「FanCenter 狀態網頁」）：以 `NT AUTHORITY\LocalService` 執行、延遲自動啟動、當掉後自動重新啟動。
3. 建立 `%ProgramData%\FanCenter\Web\` 並關閉繼承的權限：只有 SYSTEM、Administrators、這個服務（`NT SERVICE\FanCenterWeb`）與執行安裝的使用者（唯讀）能讀。
4. 註冊事件記錄來源 `FanCenterWeb`（事件檢視器 → Windows 記錄 → 應用程式）。
5. 啟動服務並檢查 `/healthz`。

再次執行就是更新（保留金鑰與歷史資料）。移除：`tools\install-web.ps1 -Uninstall`，加 `-RemoveData` 會連金鑰與歷史資料一起刪除。

**存取金鑰**在第一次啟動時自動產生（25 個字元，例如 `7KQ2M-9XAZT-…`），存在 `%ProgramData%\FanCenter\Web\access-key.txt`。複製到剪貼簿：

```powershell
Get-Content "$env:ProgramData\FanCenter\Web\access-key.txt" | Set-Clipboard
```

輸入時不分大小寫，連字號與空白可省略。要換金鑰：刪除這個檔案後重新啟動服務，所有已登入的瀏覽器會同時失效。

### 3. 用 Cloudflare Tunnel 對外

在 Cloudflare 儀表板 →「Networking」→「Tunnels」→ 選擇通道 →「Add route」→「Published application」：子網域與網域自選，Service URL 填 `http://127.0.0.1:8766`，DNS 記錄會自動建立。（舊版介面在 Zero Trust →「Networks」→「Tunnels」→「Public Hostname」。）如果 cloudflared 用本機設定檔，就在 `ingress` 的萬用規則之前加上：

```yaml
- hostname: status.example.com
  service: http://127.0.0.1:8766
```

網頁本身已經要求金鑰登入；想再多一層，可以在 Cloudflare Access 為這個網址加上 email 驗證。

### 4. 從入口網站登入（選用）

如果你有一個集中開啟各項服務的入口網站，可以由它把**加密過的**存取金鑰交給狀態網頁，按下連結就直接登入。預設不啟用，原本的登入方式不變。需要支援 ML-KEM 的 Windows（Windows 11 24H2 以後，並安裝更新）。

在 `%ProgramData%\FanCenter\Web\settings.json` 加上設定（以系統管理員身分編輯），然後重新啟動服務 `FanCenterWeb`：

```json
{
  "Web": {
    "Handoff": {
      "Portal": "https://portal.example.com",
      "Audience": "https://status.example.com",
      "Path": "/handoff",
      "Context": "handoff-v1",
      "PortalPage": "/",
      "SessionHours": 12
    }
  }
}
```

- `Portal` 是入口網站的來源、`Audience` 是狀態網頁對外的來源，都不含路徑與結尾的斜線。`Path`、`Context` 要和入口網站約定的相同。`PortalPage` 是登入失敗時連回去的頁面。
- 第一次啟用會產生私鑰 `handoff-key.bin`，並把公鑰的代號（kid）寫在事件記錄。`GET <Path>` 會回傳公鑰與 kid，在入口網站核對 kid 相同後再採用。刪除私鑰檔並重新啟動服務就會換一把，入口網站要重新核對。
- 入口網站以表單 `POST <Path>` 送出欄位 `handoff`：`v1.<kid>.<base64url(enc||ct)>`。加密是標準 HPKE（RFC 9180）Base 模式：MLKEM768-X25519（X-Wing，0x647a）、HKDF-SHA256、AES-256-GCM，info 是 `<Context>|<Audience>|<kid>`。明文 JSON 的欄位是 `v`（1）、`iss`（Portal）、`aud`（Audience）、`iat`、`exp`（最長 120 秒）、`jti`（至少 16 個字元）、`key`（存取金鑰）。
- 送出表單的頁面不能用 `Referrer-Policy: no-referrer` 或 `same-origin`，否則瀏覽器送出的 Origin 是 `null`，會被拒絕。
- 服務啟動後約一分鐘內不接受從入口網站登入（避免重新啟動前用過的內容再被使用），稍後重按即可。

### 網頁內容

外觀預設與桌面程式的總覽頁相同：深色 HUD 風格，弧形溫度儀表（目標、預測、臨界區段）、會依轉速旋轉的風扇、發光數據條。手機也能看。

- **裝置卡**：GPU（溫度儀表、板卡功耗與上限、核心負載、記憶體控制器、顯示記憶體與共用記憶體、風扇）、CPU（封裝溫度儀表、封裝功耗與上限、總負載、機殼內溫度）、記憶體・儲存（每條記憶體模組與每顆 SSD 的溫度儀表、記憶體使用量、SSD 讀寫）。
- **UPS**（有接才顯示）：負載與瓦數、輸入／輸出／電池電壓、市電或電池供電、最近的供電異常紀錄。
- **外接電源**（在設定開啟才顯示）：負載與瓦數、12V 電壓（附最低值）、電流。
- **風扇**：模式、轉速（%、RPM）、需求，以及各溫度條件的目前／預測／目標／臨界溫度與主導的條件。
- **智慧控溫**：運作狀態、聲學設定檔、智慧功耗調節、每個風扇的即時決策（主導溫度、模型可信度、需求）。
- **警示**、**功耗**（CPU 功耗上限、實際功耗、加速策略）。
- **趨勢圖**：10 分鐘、30 分鐘、6 小時、24 小時；滑過或用方向鍵查看各時間點，每張圖都能切換成表格。
- **電壓・電流**、**所有感測器**（可搜尋）。

**風格**：標題列（登入前在登入頁）的「風格」選單可以切換，每個瀏覽器各自記住。

| 風格 | 外觀 |
|---|---|
| 深空 HUD（預設） | 與桌面程式相同：深藍底、青色霓虹 |
| 夜城 | 深色夜幕、霓虹黃主調、切角面板、等寬英文小標籤，背景有緩慢漂移的光暈與星座粒子連線 |

系統開啟「減少動態」時，背景與標題的動態效果會停止。

### 安全設計

- 只綁定 `127.0.0.1`，外部只能經由反向代理連入。
- 經由反向代理以 `http://` 連入時一律 308 轉到 `https://`（依 `X-Forwarded-Proto` 或 Cloudflare 的 `CF-Visitor` 判斷），金鑰不會以明文傳送；`https` 回應加上 HSTS。不必為此開啟整個網域的「Always Use HTTPS」。
- 登入後取得簽章 Cookie（HttpOnly、Secure、SameSite=Lax，預設 30 天）；程式可改用 `Authorization: Bearer 金鑰`。
- 從入口網站登入（選用）：檢查 Origin、解密、對象、時間，同一份內容只能用一次；金鑰只在伺服器端比對，登入預設 12 小時。失敗一律顯示同一個頁面，不說明原因。
- 同一來源 15 分鐘內登入失敗（含從入口網站帶入錯誤的金鑰）10 次就暫時拒絕（經由本機反向代理時，以 `CF-Connecting-IP`／`X-Forwarded-For` 判斷來源）。
- `GET /healthz` 不需登入，只回答服務與 FanCenter 的狀態（`ok`、`starting`、`stalled`、`unreachable`、`waiting`），不含任何數值，適合給外部監看服務使用。
- 回應帶有 CSP、`X-Frame-Options: DENY`、`nosniff`、`no-referrer`，API 回應不快取。

### 歷史資料與設定

最近 30 分鐘保留每一筆讀數，24 小時內保留每分鐘的平均／最低／最高。重要的序列（有溫度角色的感測器、電壓、風扇、功耗）每 30 分鐘與服務停止時存到 `history.json.gz`，重新啟動後接續。

設定在安裝資料夾的 `appsettings.json`（`Web` 區段）：`Port`（8766）、`FanCenterUrl`（`http://127.0.0.1:8765/api/status`）、`PollSeconds`（2）、`SessionDays`（30）、`Title`（空白時用電腦名稱）。也可以用命令列參數覆寫，例如 `--Web:Port=8766`；更新時 `appsettings.json` 會被覆蓋；要保留的設定請寫在 `%ProgramData%\FanCenter\Web\settings.json`（格式相同，蓋過 `appsettings.json`，命令列參數最優先）。

---

## 資料位置

`%APPDATA%\FanCenter\`

| 檔案 | 內容 |
|---|---|
| `config.json` | 設定（每個風扇的模式與條件、功耗上限、效能模式、一般設定） |
| `models.json` | 學習到的熱模型（可在設定頁清除） |
| `recovery.json` | 還原記錄（控制硬體期間記下原始狀態，正常結束後清除） |
| `power-rails.json` | 顯示卡供電接頭的電阻基準（學習中的累積量與學到的基準；以 GPU UUID 的雜湊值區分各張卡，可在設定頁重設） |
| `ups-events.json` | UPS 記錄到的停電、電壓異常與過載（最近 100 筆） |
| `logs\fancenter-yyyyMMdd.log` | 事件記錄 |

狀態網頁（`FanCenter.Web` 服務）的資料在 `%ProgramData%\FanCenter\Web\`：

| 檔案 | 內容 |
|---|---|
| `access-key.txt` | 存取金鑰（刪除後重新啟動服務會產生新的） |
| `history.json.gz` | 24 小時內的歷史資料 |
| `settings.json` | 自訂設定（選用，更新時保留） |
| `handoff-key.bin` | 從入口網站登入用的私鑰（啟用後才有；只有 SYSTEM、Administrators 與服務能讀） |

服務的記錄寫在 Windows 事件記錄（應用程式，來源 `FanCenterWeb`）。

---

## 專案結構

```text
src/
  FanCenter.Core/          核心程式庫
    Hardware/              硬體來源：Lhm、Nvidia（NVML、NVAPI）、Msi（EC／WMI）、Minisforum（AI X1 Pro EC）、Dell（DDV WMI）、Amd（Ryzen SMU、ADL）、Ups（USB HID）、
                           PawnIO（EC／SMU 低階存取）、Windows（RAPL、電源計畫、PnP 電源狀態、NVMe、ACPI 熱區、實體網路卡）、Simulation
    Control/               訊號調理、智慧控制器、熱模型、各溫度角色的調校參數
    Engine/                控制引擎（單一控制執行緒）、快照、還原記錄、控制者鎖
    Config/ Model/ Diagnostics/
  FanCenter.App/           WPF 圖形介面（Views、ViewModels、自繪控制項、HUD 主題）
  FanCenter.Cli/           命令列工具 fancenter.exe
  FanCenter.Web/           狀態網頁（ASP.NET Core、Windows 服務；wwwroot 是純 HTML／CSS／JS，不需建置工具）
tests/FanCenter.Tests/     單元與閉迴路模擬測試（xUnit）
tools/make-icon.ps1        產生程式圖示
tools/install-web.ps1      安裝／更新／移除狀態網頁服務
sdd/archive/               各項修改的提案與驗收條件
AI-HANDOFF.md              交接文件：開發規則、設計決策、硬體知識與實機驗證紀錄
```

所有硬體存取都在控制引擎的單一執行緒進行；介面只讀取不可變的快照，設定變更以命令排入引擎佇列。

---

## 已知限制

- 主機板風扇控制依賴 LibreHardwareMonitor 對該主機板 Super I/O 晶片的支援，以及 PawnIO 驅動。
- MSI EC 控制是實驗性功能，只對已驗證的韌體開放；請勿同時使用 MSI Center 調整風扇。
- 筆電 EC 回報的「風扇工作週期」其實是該風扇曲線依自身溫度算出的需求；與實際轉速矛盾時（例如獨顯休眠、GPU 曲線需求 0% 但風扇仍隨 CPU 運轉），FanCenter 只顯示轉速。
- 智慧控溫需要一段時間（數分鐘的穩定負載）才能學到可信的熱模型；在那之前使用先驗模型，介面會顯示「先驗模型」或「模型學習中」。
- 模型修正只保留在記憶體中，不寫進 `models.json`：重新啟動後歸零，要等溫度高過模型預期、持續上升才會再修正，這段期間熱點可能比目標多衝 1–2°C。
- Minisforum AI X1 Pro 的 EC 控制只對主機板 F8BAC、BIOS 1.08 的已知配置開放。EC 沒有轉速計，風扇是否真的跟著改變只能用耳朵確認；副風扇表的選段溫度來源尚未確認（推測是 EC 0x05 的主機板溫度）。
- Ryzen SMU 的功耗上限只開放到 75 W（更高沒有驗證過），只支援 PM table 0x5D0009（Strix Point）。
- NVIDIA 顯示卡各供電輸入用的是驅動未公開的查詢，只在 RTX 3090 Founders Edition 上驗證過；其他顯示卡（例如 6-pin、16-pin 的卡）或新版驅動的資料格式可能不同，各路加總對不上時就不顯示。
- 供電接頭監測看的是整路 12 V 的電阻：
  - 單一針腳接觸不良時，電流會轉給同一路的其他針腳，整路電阻幾乎不變，抓不到。
  - 接地那一側的接頭量不到。
  - 包含 PCIe 插槽在內各路一起變差（例如電源本身或顯示卡座的供電板），和電源電壓變動分不開。
  - 要有至少兩路電流讀數，其中至少一路是線材接頭；門檻是暫定值，只在 RTX 3090 Founders Edition 上看過資料。
- Dell 桌機的風扇只供監看：DDV 介面只提供讀數，FanCenter 不使用 Dell 的風扇控制介面。
- 磁碟只在 FanCenter 啟動時偵測；執行中插拔 USB 外接碟，要重新啟動 FanCenter 才會正確更新。
- UPS 也只在啟動時偵測，而且只讀第一台；啟動後暫時中斷再接回同一台會自動恢復。只在 CyberPower CP1500PFCLCDa 上驗證過。負載是接在 UPS 上所有設備的總和，數值由 UPS 自己量測。Windows 也把 UPS 當成電池，所以感測器頁另外會有一個「電池」裝置，它的 mWh 容量不是實際值。
- 外接電源的數值是在顯示卡端推算的：不含電源的轉換損耗與顯示卡埠本身的耗電，電壓已包含線材壓降，也讀不到電源的溫度與風扇。12V 持續 10 秒低於 11.6 V 發出警告，低於 11.4 V（ATX 規格下限）發出嚴重警示並跳出通知。
- 供電異常紀錄：停電（改用電池）、市電電壓比平常高或低 10% 以上或離 UPS 的切換門檻不到 5 V、UPS 過載。UPS 約 2 秒讀一次，更短的瞬間跳動可能記錄不到，時間長度也是約略值。FanCenter 沒有執行時不會記錄；停電到關機的那一次會標示「結束時間不明」。停電、過載，以及電壓異常持續 10 秒時，會跳出 Windows 通知（只在這台電腦上，不會傳到手機）。
- 「主機與其他設備用電」是 UPS 總功率扣掉外接電源（效率以 90% 計）的 30 秒平均，包含螢幕等所有插在 UPS 上的設備，不是主機電源的實測值。

---

## 參考資料

- LibreHardwareMonitorLib：<https://www.nuget.org/packages/LibreHardwareMonitorLib>
- Linux `msi-wmi-platform` 驅動文件（MSI WMI 平台介面）：<https://docs.kernel.org/wmi/devices/msi-wmi-platform.html>
- msi-wmi-platform 風扇曲線與效能模式修補討論：<https://lkml.indiana.edu/hypermail/linux/kernel/2505.2/02237.html>、<https://patchew.org/linux/20250511204427.327558-5-lkml@antheas.dev/mbox>
- msi-ec（MSI 筆電 EC 位址配置）：<https://github.com/BeardOverflow/msi-ec>
- PawnIO 與 LibreHardwareMonitor 的低階存取討論：<https://github.com/irusanov/ZenTimings/discussions/90>
- Linux `dell-wmi-ddv` 驅動文件（Dell BIOS 的 DDV 介面）：<https://docs.kernel.org/wmi/devices/dell-wmi-ddv.html>
- LibreHardwareMonitor PR #2594（NVIDIA 電源政策查詢，各供電輸入的做法參考）：<https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/pull/2594>

---

## 授權

FanCenter 以 [MIT 授權](LICENSE) 釋出。

單一執行檔（以及〈下載〉的 Release）內含下列未經修改的第三方元件，各自依其授權散布：

| 元件 | 授權 | 原始碼 |
|---|---|---|
| .NET 執行環境與 WPF、System.* 套件（System.Management 等）；狀態網頁的 Microsoft.Extensions.*、Microsoft.Bcl.Cryptography | MIT | <https://github.com/dotnet/runtime>、<https://github.com/dotnet/wpf> |
| CommunityToolkit.Mvvm | MIT | <https://github.com/CommunityToolkit/dotnet> |
| LibreHardwareMonitorLib | MPL-2.0 | <https://github.com/LibreHardwareMonitor/LibreHardwareMonitor> |
| DiskInfoToolkit、RAMSPDToolkit-NDD、BlackSharp.Core（LibreHardwareMonitorLib 的相依元件） | MPL-2.0 | <https://github.com/Blacktempel/DiskInfoToolkit>、<https://github.com/Blacktempel/RAMSPDToolkit>、<https://github.com/Blacktempel/BlackSharp> |
| HidSharp（LibreHardwareMonitorLib 的相依元件） | Apache-2.0 | <https://software.seekye.com/hidsharp> |
| Mono.Posix.NETStandard（LibreHardwareMonitorLib 的相依元件） | MIT | <https://github.com/mono/mono> |
| PawnIO 模組（LpcACPIEC、RyzenSMU 等，內嵌於 LibreHardwareMonitorLib） | LGPL-2.1 | <https://github.com/namazso/PawnIO.Modules> |
| PawnIO 驅動安裝程式 `PawnIO_setup.exe` | 驅動為 GPL-2.0 或更新版本；安裝程式的儲存庫未標示授權，詳見 `src\FanCenter.App\ThirdParty\PawnIO\README.md` | <https://github.com/namazso/PawnIO> |
