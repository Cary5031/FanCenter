# PawnIO（內附的第三方元件）

FanCenter 內嵌 PawnIO 官方安裝程式（未經修改），在偵測到電腦尚未安裝 PawnIO 時，經使用者同意後以靜默模式安裝（`-install -silent`）。LibreHardwareMonitor 需要這個核心驅動程式才能讀取 CPU 核心溫度、主機板 Super I/O 等低階資料。

| 項目 | 內容 |
|---|---|
| 檔案 | `PawnIO_setup.exe` |
| 版本 | 2.2.0 |
| 來源 | <https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/PawnIO_setup.exe> |
| SHA-256 | `1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032`（與 winget 套件 `namazso.PawnIO` 2.2.0 相同） |
| 數位簽章 | namazso（O=namazso, CN=namazso.eu） |
| 作者 | namazso &lt;admin@namazso.eu&gt;，<https://pawnio.eu> |

## 授權

PawnIO 驅動程式以 **GNU General Public License v2.0 或更新版本** 授權（含作者的連結例外條款），原始碼：<https://github.com/namazso/PawnIO>。

安裝程式（PawnIO.Setup）的儲存庫沒有另外標示授權。FanCenter 只轉發未修改的官方檔案；若要公開散布包含此檔案的 FanCenter，請依 GPL v2 附上上述原始碼位置，必要時向作者確認安裝程式的散布條件。

更新版本時：替換 `PawnIO_setup.exe`，並同步修改 `Infrastructure\PawnIoSetup.cs` 的版本與 SHA-256。
