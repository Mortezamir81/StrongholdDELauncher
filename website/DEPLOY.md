# راهنمای بالا آوردن وب‌سایت روی Nginx ویندوز

این وب‌سایت کاملاً ایستا (HTML / CSS / JS) است و برای اجرا نیازی به Node.js یا بیلد ندارد.

## ۱. کپی کردن فایل‌ها روی سرور
کل محتوای پوشه `website` (شامل پوشه `downloads` و فایل `StrongholdLegendsLauncher_Setup_v1.0.14.exe`) را روی سرور ویندوز کپی کنید؛ مثلاً:
`C:\nginx\html\stronghold-web`

(فایل‌های `nginx.conf.example`، `DEPLOY.md` و `.gitignore` را لازم نیست روی سرور عمومی بگذارید.)

## ۲. تنظیم ساب‌دامنه در DNS
در پنل دامنه، یک رکورد `A` برای ساب‌دامنه (مثلاً `legends.yourdomain.ir`) بسازید و روی IP سرور ویندوز تنظیم کنید.

## ۳. تنظیم Nginx ویندوز
1. فایل `C:\nginx\conf\nginx.conf` را باز کنید.
2. محتوای `nginx.conf.example` را داخل بلوک `http { ... }` اضافه کنید (یا به عنوان فایل جدا در `conf/sites/` بسازید و با `include` اضافه‌اش کنید).
3. `legends.yourdomain.ir` را با ساب‌دامنه واقعی‌تان عوض کنید و مسیر `root` را اگر متفاوت است اصلاح کنید (حتماً با `/` نه `\`).
4. در PowerShell یا CMD این دو دستور را بزنید:
   ```powershell
   nginx -t
   nginx -s reload
   ```

## ۴. SSL (HTTPS)
اگر پشت Cloudflare نیستید، روی سرور ویندوز با ابزار **win-acme** گواهی رایگان Let's Encrypt بگیرید، مسیر فایل‌های گواهی را در بلوک `443 ssl` قرار دهید و دوباره `nginx -t` و `nginx -s reload` بزنید.

## ۵. به‌روزرسانی نصب‌کننده در آینده
1. فایل `Release_Manager.bat` را باز کنید و گزینه `[1]` را بزنید تا `Setup.exe` جدید در `dist/` ساخته شود.
2. فایل جدید را داخل `C:\nginx\html\stronghold-web\downloads\` کپی کنید (و نسخه قبلی را پاک کنید).
3. در `config.js` این سه خط را عوض کنید: `installerUrl`، `installerFileName` و `installerVersion` (و اگر حجم تغییر کرد `installerSizeText`).
