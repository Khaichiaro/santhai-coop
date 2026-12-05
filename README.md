# Santhai Co-op (mod ไม่เป็นทางการ)

mod BepInEx สำหรับเกม Santhai (Hardworker Studio) เพื่อให้เล่นด้วยกันแบบ host / เชิญเพื่อนผ่าน Steam

> ไม่ได้เกี่ยวข้องกับผู้พัฒนาเกม · ห้ามแจกไฟล์ของเกมหรือโค้ดที่แกะจากเกม · ทุกคนต้องซื้อเกมเอง
> mod ไม่แตะระบบล็อกอิน / Cloud Save / การซื้อของในเกม

## สถานะ: ขั้น 1 — Lobby + เชื่อมต่อ P2P

- [x] Host สร้าง Steam Lobby (เฉพาะเพื่อน, สูงสุด 4 คน)
- [x] เชิญเพื่อนผ่าน Steam overlay / เพื่อนกด "Join Game" จากรายชื่อเพื่อน / รับเชิญตอนเกมยังไม่เปิด (`+connect_lobby`)
- [x] เชื่อม P2P ผ่าน Steam relay (ไม่ต้องเปิดพอร์ต) แบบดาว: client คุยกับ host เท่านั้น
- [x] ตรวจเวอร์ชัน mod ให้ตรงกัน, แสดง ping
- [ ] ขั้น 2: เห็นตัวละครของกันและกัน
- [ ] ขั้น 3: host คุมเวลา/ฉาก, client ไม่เซฟทับ

## วิธีเล่น

1. เปิดเกม **ผ่าน Steam** (ต้องใช้ Steam overlay)
2. กด **F8** เปิดหน้าต่าง co-op (เปลี่ยนปุ่มได้ใน `BepInEx/config/com.santhaicoop.mod.cfg`)
3. Host: กด **Host a game** → **Invite friends**
4. เพื่อน: รับคำเชิญใน Steam หรือคลิกขวาชื่อ host ในรายชื่อเพื่อน → **Join Game**
5. ในหน้าต่างจะเห็นรายชื่อผู้เล่นและ ping (ms) = เชื่อมต่อสำเร็จ

ตอนนี้ยังไม่ได้แชร์อะไรในเกม — ขั้นนี้แค่ทดสอบว่าเชื่อมต่อกันได้

## ติดตั้งให้เพื่อน

1. ติดตั้ง [BepInEx 5.4.23.6 win x64](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.6) โดยแตกไฟล์ลงโฟลเดอร์เกม (ที่มี `Santhai.exe`)
2. เปิดเกมหนึ่งครั้งแล้วปิด (BepInEx จะสร้างโฟลเดอร์)
3. คัดลอก `SanthaiCoop.dll` ไปที่ `BepInEx/plugins/SanthaiCoop/`

## Build

```powershell
dotnet build -c Release
```
build แล้วจะคัดลอกไปโฟลเดอร์เกมให้อัตโนมัติ (ค่าเริ่มต้น `D:\SteamLibrary\steamapps\common\Santhai`,
เปลี่ยนด้วย `-p:GameDir=...`, ปิดการคัดลอกด้วย `-p:Deploy=false`) · ต้องปิดเกมก่อน build ไม่งั้นไฟล์ถูกล็อก

log อยู่ที่ `<เกม>/BepInEx/LogOutput.log`

## ถอนการติดตั้ง

ลบ `winhttp.dll` ออกจากโฟลเดอร์เกม (ปิด BepInEx ทั้งหมด) หรือลบเฉพาะ `BepInEx/plugins/SanthaiCoop`
หรือใช้ Steam → Properties → Installed Files → Verify integrity

## สำรองเซฟ

`backup/2026-12-05/` — `lsg.es3` (เซฟหลัก อยู่ใน `Santhai_Data/`), PlayerPrefs (`playerprefs.reg`), LocalLow
กู้คืน: คัดลอก `lsg.es3` กลับไป `Santhai_Data/` และดับเบิลคลิก `playerprefs.reg`

## โครงสร้าง

| ไฟล์ | หน้าที่ |
|---|---|
| `src/Plugin.cs` | จุดเริ่ม BepInEx, config |
| `src/CoopSession.cs` | Steam Lobby, เชิญ/เข้าร่วม, จัดการ peer, ping |
| `src/SteamTransport.cs` | ส่ง/รับข้อความผ่าน ISteamNetworkingMessages |
| `src/Protocol.cs` | รูปแบบข้อความ (Hello / Ping / Pong) |
| `src/CoopUI.cs` | หน้าต่าง F8 (IMGUI) |
# santhai-coop
