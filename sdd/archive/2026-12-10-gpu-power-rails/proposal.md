# 提案：gpu-power-rails

- 類型：新功能
- 日期：2026-12-10

讓 FanCenter 顯示 NVIDIA 顯示卡各供電輸入的功耗、電流與電壓，例如 PCIe 插槽、8-pin #1、8-pin #2。

## 為什麼做

- 使用者想知道顯示卡從 PCIe 插槽和兩個 8-pin 各吃多少電。
- 目前 FanCenter 只有總功耗：
  - NVML 只提供板卡總功耗。
  - LibreHardwareMonitor 0.9.6 只有占 TDP 的百分比（GPU、Board 兩項）。它的「Power Monitor」只支援外接的 WireView Pro II，不讀顯示卡本身。
- NVIDIA 沒有公開的介面提供分路讀數。GPU-Z、HWiNFO 讀得到，但不公開做法。

## 實機探測（第二台測試機，RTX 3090 Founders Edition，`SUBSYS_147D10DE`）

- 用 LibreHardwareMonitor 未合併的 PR #2594 找到的兩個未公開 NVAPI 查詢：
  - `NvAPI_GPU_ClientOcInfoGetStatus`（0x67F31384）
  - `NvAPI_GPU_ClientOcMeasurementGetStatus`（0x31B7A4CD）
- 這版驅動接受 PR 裡較舊的資料格式（mode 0）。
- 回報的電源政策項目中，有三路輸入，每一路有功耗與電流兩項：
  - 功耗是類型 3、單位 0（mW）；電流是類型 4、單位 1（mA）；兩者用通道編號配對。
  - 依驅動附帶的上限，可以判斷是哪一種接頭：通道 4 預設 66 W、最高 78 W，是 PCIe 插槽；通道 5、6 各是預設 150 W、最高 175 W，是 8-pin。
  - 這張卡上其實是 12-pin 接頭，驅動把它分成兩路，對應轉接線上的兩個 8-pin。
- 讀數：三路相加與板卡總功耗（類型 0）完全相同（例如 19.43 + 42.47 + 43.93 = 105.82 W），也和 NVML 一致。功耗除以電流約 12.26 V。
- 一次查詢約 5 ms，可以每個週期讀。
- 測試期間沒有顯示驅動錯誤，只讀不寫，休眠中的 RTX 4070 Laptop 沒有被查詢。

## 要改什麼

### 讀取（`Hardware/Nvidia/`）

- **NVAPI 介面**：新增 `NvApiNative`，只做四件事：初始化、列舉實體 GPU、取得 PCI 匯流排編號，以及上面兩個電源政策查詢。找不到 `nvapi64.dll`、初始化失敗或缺少函式時，就當作沒有這項功能。
- **資料格式與判斷**：新增 `GpuPowerRails`。
  - 支援 PR #2594 的兩種資料格式，依序嘗試。
  - 判斷規則寫成靜態方法，可以做單元測試：
    - 只採用上限有效的項目：大於 0 且小於「不設限」（1001000）。
    - 板卡總功耗：類型 0、單位 0。
    - 輸入功耗：類型 3、單位 0。
    - 輸入電流：類型 4、單位 1，依通道編號和功耗配對。
  - 依預設上限命名：66 W（含）以下是「PCIe 插槽」，6-pin（75 W）、8-pin（150 W）、16-pin（300 W 以上），其他是「供電輸入」。同類有多路時依通道編號加上 #1、#2。
  - **安全檢查**：啟動時讀一次。各路功耗加總和板卡總功耗相差在 10%（或 5 W）以內，才建立感測器。對不上，代表這張卡的資料格式和這裡的判斷不同，那就不顯示，以免顯示錯誤的數字。
- **接到 NVML 來源**：在 `NvmlProvider` 裡，依 PCI 匯流排編號把 NVAPI 的 GPU 對應到 NVML 的 GPU。
  - 啟動時處於 D3 休眠的 GPU 不探測。
  - 輪詢沿用 `GpuWakeGuard`，所以休眠中的卡不會被叫醒。

### 顯示

- 每一路建立三個感測器，掛在同一張卡的裝置下：
  - 功耗（W），例如「PCIe 插槽功耗」「8-pin #1 功耗」
  - 電流（A），例如「PCIe 插槽電流」
  - 電壓（V）：用功耗除以電流推算；電流低於 0.05 A 時不顯示
- 只供顯示，不設定控溫角色。
- 感測器頁、命令列 `list` 自動出現，不改介面程式碼。
- 設定頁「NVIDIA NVML」的狀態加上「N 張可讀各供電輸入」。啟動時在記錄檔寫一行，列出讀到的供電輸入。

### 這次不做

- 依各路上限發出警示（例如 8-pin 超過 150 W）
- 用 I2C 直接讀卡上的電源監測晶片（INA3221）
- 其他電源政策項目（核心電壓軌的功耗與電流等），意義還不確定
- PCIe 連線狀態（世代、通道數）

### 已確認（2026-12-10）

- 使用者先同意在背景運算停止時做唯讀探測（「好，運算停了，請試試看」），看過結果後要求加入感測器（「好，另一邊推送完了，請抓下來後加入感測器」）。
- 範圍依上一輪的說明：PCIe 插槽、8-pin #1、8-pin #2 的功耗、電流與推算電壓，只供顯示。

## 影響範圍

- 新增
  - `src/FanCenter.Core/Hardware/Nvidia/NvApiNative.cs`
  - `src/FanCenter.Core/Hardware/Nvidia/GpuPowerRails.cs`
  - `tests/FanCenter.Tests/GpuPowerRailsTests.cs`
- 修改
  - `src/FanCenter.Core/Hardware/Nvidia/NvmlProvider.cs`：對應 NVAPI GPU、建立與更新感測器、狀態文字
  - `README.md`：〈支援的硬體來源〉加上 NVAPI 一列與說明
- 不動：圖形介面（App）、命令列（Cli）、控制引擎與設定（Engine、Config）
