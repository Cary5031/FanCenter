# 提案：add-dell-ddv-fan

- 類型：新功能
- 日期：2026-12-10

讓 FanCenter 在 Dell 電腦上透過 BIOS 的 DDV WMI 介面讀取風扇轉速。只讀，不控制。

## 為什麼做

- 在這台 Dell OptiPlex Micro 7010（主機板 0KYWH7、BIOS 1.38.0）上，FanCenter 一個風扇都偵測不到。12/09 和 12/10 的事件記錄都是「0 個可控風扇」，總覽和風扇頁都沒有風扇。
- FanCenter 現有的風扇來源都不適用這台：
  - LibreHardwareMonitor 透過主機板的 Super I/O 晶片讀風扇。這台在 0x2E 只讀到無效的晶片 ID `0xFE00`，0x4E 沒有回應。Dell 的風扇由自家的 EC 和 BIOS 管理，不經過 Super I/O。
  - NVIDIA NVML、AMD ADL、MSI EC、Minisforum EC 都不是這台的硬體。
- Dell BIOS 另外提供 DDV WMI 介面：`root\WMI` 的 `DDVWmiMethodFunction`，GUID `8A42EA14-4F2A-FD45-6422-0087F7A7E608`。在這台實測的結果：
  - `ReturnVersion` 回傳介面版本 3
  - `FanSensorInformation` 回傳 `00 4B 08 FF`，代表一個 CPU 風扇、2123 RPM。連續取樣數值會變，是即時讀數。
  - 每次呼叫約 16–34 ms，包含 PowerShell 的額外開銷
- Linux 核心的 `dell-wmi-ddv` 驅動就是用這個介面讀 Dell 的風扇，資料格式可以照它。不過 Dell 沒有公開文件，格式是社群逆向工程得來的，解析時要嚴格檢查。

## 要改什麼

### 新增硬體來源「Dell BIOS (DDV)」（唯讀）

- **找介面**：啟動時尋找啟用中的 `DDVWmiMethodFunction`。找不到就不啟用，狀態寫「沒有 Dell DDV WMI 介面（非 Dell 系統或 BIOS 不支援）」。
- **檢查版本**：只接受介面版本 2 和 3，和 Linux 驅動相同。其他版本不啟用，狀態寫出讀到的版本。
- **讀風扇**：呼叫 `FanSensorInformation`。資料是每個風扇 3 個位元組（類型 1 位元組、轉速 2 位元組 little-endian），最後接一個 `0xFF`。以下情況視為讀取失敗，轉速顯示「無資料」，不顯示猜測的數字：
  - 長度不是「3 的倍數加 1」
  - 最後一個位元組不是 `0xFF`
  - 宣告的長度超過實際收到的資料
- **建立風扇**：每個風扇建立兩樣東西：
  - 一個轉速感測器（RPM）
  - 一個「僅監控」的風扇通道。它不能控制，原因寫「Dell BIOS 的 DDV 介面只提供轉速讀數，沒有提供由軟體控制風扇的方法。」

  啟動時回報 0 個風扇就不啟用，狀態寫「DDV 介面沒有回報風扇」。風扇只在啟動時登錄一次：之後讀到的數量變少，少掉的顯示無資料；數量變多則忽略，重新啟動 FanCenter 才會加入。
- **掛載位置**：風扇掛在既有的主機板裝置下，這台就是 LHM 建立的「Dell 0KYWH7」。沒有主機板裝置時自行建立一個。
- **風扇名稱**：依類型代碼命名，對照表取自 Linux 驅動。同名的風扇加序號，例如「系統風扇 2」。識別碼依回應中的順序編號，之後不會改變。

  | 代碼 | 名稱 |
  |---|---|
  | 0x00 | CPU 風扇 |
  | 0x01 | 系統風扇 |
  | 0x02 | 顯示卡風扇 |
  | 0x03 | 電源供應器風扇 |
  | 0x04 | 晶片組風扇 |
  | 0x05 | 記憶體風扇 |
  | 0x06 | PCI 風扇 |
  | 0x07 | 硬碟風扇 |
  | 0x11–0x14 | 擴充座的系統／顯示卡／電源供應器／晶片組風扇 |
  | 其他 | 風扇（類型 0xNN） |

- **讀取頻率**：每 2 秒讀一次，和「ACPI 熱區」相同，仍在感測器的新鮮期限內。使用者在感測器頁停止讀取主機板裝置時，就不再呼叫 DDV。
- **安全**：只呼叫 `ReturnVersion`、`FanSensorInformation` 兩個查詢方法，不寫入任何硬體設定，也不需要安裝驅動。
- **可測試**：WMI 存取抽成一個小介面，測試時換成假物件，做法照 X1 Pro 的 `FakeEc`。

### 顯示：不改介面程式碼

FanCenter 本來就支援「僅監控」的風扇，MSI EC 在控制關閉時就是這樣顯示。新的風扇會自動出現在：

- 命令列 `list`：硬體提供者清單、主機板下的轉速感測器與風扇通道
- 命令列 `monitor`：每行出現「主機板[CPU 風扇 2120]」
- 圖形介面：總覽的風扇區、風扇頁（標示「僅監控」並顯示原因）、感測器頁、設定頁的「硬體來源」

### 這次不做

- 風扇控制：DDV 沒有控制方法。BIOS 的 `FanCtrlOvrd` 只能切成全速；`ecinterface` 的 EC 直通沒有文件，風險不明。
- DDV 的溫度感測器（CPU、Ambient、Memory 等），以及電池相關的方法

## 影響範圍

- 新增
  - `src/FanCenter.Core/Hardware/Dell/DellDdvWmi.cs`：WMI 存取（小介面與真實實作）
  - `src/FanCenter.Core/Hardware/Dell/DellDdvProvider.cs`：硬體來源、資料解析、風扇名稱、唯讀風扇通道
  - `tests/FanCenter.Tests/DellDdvTests.cs`：單元測試
- 修改
  - `src/FanCenter.Core/Hardware/ProviderFactory.cs`：加入新來源，放在 LHM 之後
  - `README.md`：〈支援的硬體來源〉表格、〈專案結構〉
- 不動：控制引擎（Engine）、圖形介面（App）、命令列（Cli）
