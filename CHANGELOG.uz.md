# O'zgarishlar Tarixi

## [3.1.0] - 2026-12-16

### ✨ Qo'shildi

- `IStream.ConnectAsync(CancellationToken)` — bekor qilinadigan ulanish (standart amalga oshirish bilan, eski implementatsiyalar buzilmaydi)
- `BaseStream.SignalConnectionLost` / `ClearConnectionLost` — ulanish uzilganda kutayotgan o'qishni darhol xato bilan tugatish

### 🐛 Tuzatildi

- `TcpStream`: masofaviy tomon ulanishni yopsa yoki reset qilsa, o'qish timeout kutmasdan `IOException` bilan tugaydi; `IsConnected` false bo'lib, keyingi yozish qayta ulanadi
- `TcpStream`: 7E1 yuborishda juft juftlik biti qo'yiladi (`MqttStream` bilan bir xil; avval faqat 7-bit tozalanardi)
- `TcpStream`: SuperSimpleTcp'ning sinxron ulanishi o'rniga `TcpClient.ConnectAsync` va asinxron qabul sikli; yopishda linger 0 (TIME_WAIT'da portlar tugamaydi)
- `MqttStream`: ulanish va yozish xatolari yutilmaydi — chaqiruvchiga chiqadi; ulanish va yozishga 5 s chegara (`TimeoutException`), bekor qilinsa `OperationCanceledException`
- `MqttStream`, `TcpStream`: 7E1 chaqiruvchining massivini o'zgartirmaydi (qayta yuborishda juftlik biti buzilmaydi)
- Sinxron `Write`/`Connect`/`Close` xato va timeout'ni yutmaydi

### 🚀 Optimallashtirildi

- `BaseStream`: buferdagi baytlar CTS/taymer yaratmasdan o'qiladi; `ReadUntilAsync` ~19x tez, allokatsiya ~20x kam
- `SerialStream`: `DataReceived` o'rniga bitta asinxron o'qish sikli, yozish `BaseStream.WriteAsync` orqali

### 🔄 O'zgartirildi

- Tashqi bekor qilish endi `OperationCanceledException` (avval `TimeoutException`)
- `System.IO.Ports` 11.0.1, `SuperSimpleTcp` 3.2.5

---

## [3.0.1] - 2026-07-27

### 🐛 Tuzatildi

- `Flush` metodidagi poyga holati (race condition) tuzatildi — `_currentChunk` dan snapshot olish orqali
- Timeout sodir bo'lganda holatni tiklash (reset) qo'shildi

### 🚀 Optimallashtirildi

- Kanal I/O operatsiyalari baytma-bayt o'rniga `byte[]` bloklarida bajarildi

### 🔄 O'zgartirildi

- `System.IO.Ports` paketi `10.0.8` versiyasiga yangilandi

---

## [3.0.0] - 2026-04-22

### 🗑️ O'chirildi

- `MqttManagedClient` qo'llab-quvvatlashi olib tashlandi (`MqttStream`)

### ✨ Qo'shildi

- MQTT client ulanishi uchun `CancellationToken` orqali bekor qilish imkoniyati qo'shildi
- `SerialStream` sinfiga ketma-ket port parametrlarini sozlash uchun yangi xususiyatlar qo'shildi

### 🔄 O'zgartirildi

- `System.IO.Ports` paketi `10.0.7` versiyasiga yangilandi
- Boshqa bog'liqliklar yangilandi

---
