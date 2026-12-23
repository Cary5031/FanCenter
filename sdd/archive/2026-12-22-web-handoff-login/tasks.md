# 任務：web-handoff-login

- [x] 1. 可行性（暫存資料夾）：.NET 9 解開 Python 參考實作加密的內容，1500 組隨機金鑰全部成功；確認 CNG 對 X25519 的限制（沒有附公鑰時，私鑰要先 clamp；不在曲線上的點丟 `PlatformNotSupportedException`）
- [x] 2. `HandoffOptions` 與資料夾的 `settings.json`
- [x] 3. `HandoffKey`：金鑰對、私鑰檔與權限、HPKE 解密
- [x] 4. `HandoffVerifier`：依序檢查與重放防護
- [x] 5. `HandoffEndpoint`：GET／POST、失敗頁面、登入 Cookie（`AccessGuard` 可以指定效期）
- [x] 6. 測試：`HandoffTests` 74 個（含 Python 產生的固定向量、同一份內容同時送出、實際的 HTTP 端點）
- [x] 7. Debug 與 Release 建置都 0 警告、0 錯誤，全部 338 個測試通過
- [x] 8. 瀏覽器測試（無頭 Edge、測試執行個體、假的入口網站）：新分頁表單 POST 後直接進入首頁；入口頁是 `Referrer-Policy: no-referrer` 時 Origin 是 null，被拒絕
- [x] 9. 開發機的狀態網頁服務更新成本機建置 `1.8.0-dev`，再安裝一次確認 `kid`、權限與設定都保留；經公開網址驗證
- [x] 10. 更新 README 與 AI-HANDOFF
- [x] 11. 入口網站啟用後，從實際的入口網站按一次確認（2026-12-22，使用者本人登入成功）
- [x] 12. 使用者同意後發佈 v1.8.0（單一執行檔與狀態網頁的 zip，附 SHA-256）；開發機的 FanCenter 與狀態網頁服務都更新成 v1.8.0，經公開網址驗證
