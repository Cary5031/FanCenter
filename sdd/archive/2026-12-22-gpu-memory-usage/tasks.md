# 任務：gpu-memory-usage

- [x] 1. 調查（唯讀）：從 `/api/status` 找出兩張顯示卡的記憶體感測器、單位與數值（NVML、LHM 的驅動讀數與 D3D 統計）
- [x] 2. `SensorRole` 新增 `GpuMemoryUsed`、`GpuMemoryTotal`、`GpuSharedMemoryUsed`、`GpuSharedMemoryTotal` 與顯示名稱
- [x] 3. `NvmlProvider`：顯示記憶體已用／總量標上角色（優先序 1）
- [x] 4. `LhmProvider.GpuMemoryRole`：驅動回報的 GPU Memory Used／Total（優先序 2）、D3D 共用記憶體已用／上限；D3D 專用記憶體不給角色
- [x] 5. `SimulatedProvider`：GPU 的顯示記憶體已用／總量與共用記憶體已用，跟著負載慢慢變化，不取亂數
- [x] 6. 桌面程式：總覽的顯示卡卡片加「顯示記憶體」「共用記憶體」兩列與說明（`MetricViewModel.Tip`、`Ui.Gigabytes`）
- [x] 7. 狀態網頁：顯示卡卡片加同樣兩列；數據列可以不畫橫條（`bar: false`），卡片結構鍵包含這一點
- [x] 8. 測試：`GpuMemoryRolesUseOneSourcePerCard`（10 個情況）、`EverySensorRoleHasADisplayName`、`GpuReportsMemoryUsageOncePerRole`
- [x] 9. Debug 與 Release 建置都 0 警告、0 錯誤，全部 264 個測試通過
- [x] 10. 截圖檢查：模擬模式（LLM 階段，20.1 / 24 GB）與開發機實機（3090 23.3 / 24 GB、890M 0.8 / 4 GB）；狀態網頁的桌機與手機寬度
- [x] 11. 開發機更新成本機建置 `1.7.0-dev`（FanCenter 與狀態網頁服務），經 Cloudflare 驗證網頁送出新的 `app.js`
- [x] 12. 更新 README 與 AI-HANDOFF
- [x] 13. 使用者同意後發佈 v1.7.0（單一執行檔與狀態網頁的 zip，附 SHA-256）；開發機更新成 v1.7.0：4 個風扇都取得控制、沒有警告；狀態網頁服務用 Release 的 zip 更新後經 Cloudflare 驗證
