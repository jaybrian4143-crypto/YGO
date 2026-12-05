# YGO區網版

使用Windows上的YgoMaster v1.80，讓同一個區網或VPN的玩家進入同一台主機的決鬥房間。

## 下載與遊玩

1. 在每台電腦備妥相容的Steam版Master Duel及完整遊戲資料。這個版本對應PC遊戲2.9.0。
2. 從[最新發行版](https://github.com/jaybrian4143-crypto/YGO/releases/latest)下載單一程式 **YGO-LAN.exe**。已有本地遊戲副本時，可將程式放在該副本的masterduel.exe旁以沿用原有進度。放在其他地方會沿用上次使用的位置，或自動尋找Steam安裝，必要時請選取遊戲。
3. 雙方連入同一個區網或VPN。一人選擇和朋友共用的網路，按「開設主機」。初次開設時Windows可能要求同意設定該介面的防火牆。主機要保持開啟。
4. 朋友雙擊同一版本，選主機後按「加入主機」。VPN若不轉送廣播，主機可按「複製邀請碼」，朋友貼上即可。這個邀請碼用來連到主機；進入遊戲後，在「DUEL → Duel Room (PvP)」建立或加入遊戲房間。

主機與朋友必須能經所選網路互相連線。探索和邀請使用UDP 4987，遊戲使用TCP 4988與4989。邀請碼可在不支援廣播的網路使用，雙方仍須有點對點連線權限。房間和進度保存在當次所選主機。請從同一個主機位址重新加入，以使用原有玩家身分。

## 商店與更新

從v1.0.2起，開啟啟動器時若有新的正式Release，按「更新」即可下載、安裝並重新開啟遊戲啟動器。程式會核對GitHub發行檔的大小、SHA-256和版號，再更新原位置的啟動器與已安裝的遊戲套件。原有玩家進度、牌組和玩家設定會保留。請先退出遊戲並等玩家離線，關閉區網主機後再更新。選「稍後遊玩」即可繼續使用當前版本。離線時仍可和相同版本的玩家連線。

**第一次從v1.0.1升級**：舊版內建的通知只會開啟發行頁。如果桌面圖示已接上更新器，雙擊原圖示後按「更新」即可。其他仍使用原始v1.0.1的電腦，可從[v1.0.2發行頁](https://github.com/jaybrian4143-crypto/YGO/releases/tag/v1.0.2)取得一次性的YGO-Update.exe，將它放在舊版YGO-LAN.exe或YGO區網版.exe旁並開啟。升級完成後，使用同一份遊戲啟動器就能接收後續更新。

本版收錄截至2026年12月5日能核對的商品。當期核對範圍、載入數量與來源見[商品更新紀錄](CATALOG.md)。

## 發布更新

維護者可修改catalog裡的商品檔和相關卡表，並在VERSION提高三段式版號。Windows需要Python 3.10以上與.NET Framework 4.8。建置流程會從上游下載固定版本、核對SHA-256，並產生一個包含遊戲模組的Windows啟動器。

在倉庫根目錄執行：

~~~powershell
python build.py --test
~~~

將已測試的修改提交並推送後，再從GitHub建立正式Release。標籤使用v加上VERSION的數字，並以原名上傳build下對應版號資料夾中的YGO-LAN.exe，再將Release設為Latest。更新器使用GitHub提供的資產SHA-256；請保留發行檔的原始名稱並為每次更新提高版號。草稿與預發行不會觸發一般玩家的更新通知。Steam客戶端、玩家資料及身分設定不屬於發行內容。

上游專案為[pixeltris/YgoMaster](https://github.com/pixeltris/YgoMaster)。原版程式授權收錄於[YgoMaster-LICENSE.txt](YgoMaster-LICENSE.txt)。
