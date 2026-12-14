# 任務：status-web

- [x] 1. `StatusReport`：狀態格式（schema 1）、非有限數值轉 null、JSON 選項
- [x] 2. `AppConfig`：`StatusApiEnabled`（預設關閉）、`StatusApiPort`（8765）
- [x] 3. `StatusApi`：只綁 127.0.0.1、GET／HEAD、Host 檢查（421）、快取、設定變更時啟動／停止；設定頁勾選框與狀態文字
- [x] 4. `StatusReportTests`：與快照一致、camelCase 與列舉名稱、第一個 tick 前為 null、非有限數值
- [x] 5. `FanCenter.Web`：輪詢、狀態判斷、歷史（原始＋每分鐘）與存檔、金鑰登入、Cookie、失敗鎖定、安全標頭、`/healthz`、http 轉 https
- [x] 6. 前端：登入、總覽、風扇、功耗、趨勢圖（含表格檢視、鍵盤）、電壓、所有感測器；手機
- [x] 6a. 前端改成與桌面程式相同的 HUD 外觀：弧形儀表（ArcGauge 幾何）、旋轉風扇（FanSpinner 扇葉）、發光數據條、切角面板；智慧控溫、警示、功耗放右欄；趨勢圖類別色改用 HUD 色相（深色背景驗證通過）
- [x] 7. `tools/install-web.ps1`：安裝、更新、移除；資料夾權限；事件記錄來源；Windows PowerShell 5.1 與 pwsh 都能執行
- [x] 8. README 與 AI 交接文件
- [x] 9. 建置 0 警告、0 錯誤；全部測試通過（245 個）
- [x] 10. 實機（AI X1 Pro）：本機 API、網頁服務、Cloudflare Tunnel 對外連線

## 驗收條件

- 情境：設定頁勾選「提供本機狀態 API」後，`http://127.0.0.1:8765/api/status` 回 JSON；取消勾選後停止
- 情境：本機 API 收到 POST 回 405，未知路徑 404，Host 不是本機回 421；只綁 127.0.0.1
- 情境：網頁服務沒帶金鑰回 401，錯的金鑰 401，表單格式 415，正確金鑰 204 並設定 HttpOnly／Secure／SameSite=Lax 的 Cookie
- 情境：經 Cloudflare 連線時，登入記錄是訪客的公開 IP；以 http 連入一律 308 轉 https
- 情境：FanCenter 沒有執行或沒開 API 時，網頁顯示「讀不到 FanCenter」，服務照常運作
- 情境：服務以 LocalService 執行；金鑰資料夾一般使用者讀不到（安裝的使用者除外）
- 情境：瀏覽器登入後顯示 5 張趨勢圖，重新整理免登入；手機寬度版面正常
- 情境：網頁有弧形溫度儀表（CPU、GPU、每條記憶體模組、每顆 SSD）與旋轉的風扇，外觀與桌面程式總覽頁一致
- 情境：Release 建置 0 警告；原有的 241 個測試與新增的測試全部通過
