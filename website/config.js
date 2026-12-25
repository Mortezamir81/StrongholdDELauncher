/**
 * تنظیمات اصلی وب‌سایت — برای تغییر آدرس نصب‌کننده یا سرور، فقط همین فایل را ویرایش کنید.
 */
window.SITE_CONFIG = {
  // آدرس همان سروری که لانچر عکس‌ها و محتوا را از آن می‌خواند
  apiBaseUrl: "https://updater.alcatrack.ir",
  gameId: "strongholdlegends",

  // آدرس دانلود مستقیم فایل نصب‌کننده (Setup.exe)
  // اگر فایل را در پوشه downloads کنار همین سایت گذاشتید، همین مسیر نسبی کار می‌کند.
  // اگر روی سرور دیگری (مثل updater.alcatrack.ir) آپلود کردید، آدرس کامل https://... را بنویسید.
  installerUrl: "/downloads/StrongholdLegendsLauncher_Setup_v1.0.14.exe",
  installerFileName: "StrongholdLegendsLauncher_Setup_v1.0.14.exe",
  installerVersion: "1.0.14",
  installerSizeText: "حدود ۴۹ مگابایت",

  // اطلاعات کلی حجم بازی (برای نمایش در بخش دانلود و سوالات پرتکرار)
  gameCompressedSizeText: "حدود ۳٫۳ گیگابایت",
  gameDiskSpaceText: "۱۵ گیگابایت",

  // لینک اختیاری گروه/کانال پشتیبانی (اگر خالی باشد، نمایش داده نمی‌شود)
  communityUrl: "https://t.me/strongholdRemaster",
  communityLabel: "کانال تلگرام و اخبار",

  // بازنویسی متن‌های فنی سرور به زبان ساده و فارسی روان (تصاویر همچنان مستقیم از سرور لانچر لود می‌شوند)
  friendlyComparisonText: {
    wall: {
      category: "قلعه و دیوار",
      title: "دیوارهای قلعه و برج ویران",
      description: "سنگ‌چین دیوارها، برگ درختان، نور و کف آب در نسخه بازسازی‌شده خیلی واضح‌تر و زنده‌تر دیده می‌شوند."
    },
    ice_castle: {
      category: "قلعه و دیوار",
      title: "قلعه یخی و برج‌های برفی",
      description: "سایه‌ها عمیق‌تر شده و جزئیات سنگ‌های برفی و برج‌ها حتی از نمای دور هم کاملاً خوانا است."
    },
    island: {
      category: "محیط و آب",
      title: "نمای کلی جزیره و آب",
      description: "شفافیت آب، بافت صخره‌ها، رنگ چمن و سایه درختان را مستقیماً با نسخه قدیمی مقایسه کنید."
    },
    keep: {
      category: "قلعه و دیوار",
      title: "برجک و ساختمان‌های نزدیک",
      description: "در نمای نزدیک، جزئیات چوب، سقف ساختمان‌ها، سنگ‌چین و پوشش زمین کاملاً تازه شده‌اند."
    },
    bridge: {
      category: "محیط و آب",
      title: "رودخانه، پل و دیوار ساحلی",
      description: "بستر رودخانه، صخره‌های کناری و دیوار ساحلی با وضوح بسیار بالاتر و رنگ طبیعی‌تر دیده می‌شوند."
    },
    dark_base: {
      category: "محیط و آب",
      title: "سرزمین تاریک و قلعه مودرد",
      description: "فضاهای تاریک دیگر گنگ و بی‌جزئیات نیستند؛ نور آتش و بافت زمین در شب هم واضح است."
    },
    iron_mine: {
      category: "محیط و آب",
      title: "معادن آهن در برف",
      description: "جزئیات زمین برفی، صخره‌های یخی، سنگ آهن و کارگاه‌ها با وضوح بیشتری رندر می‌شوند."
    },
    battle: {
      category: "محیط و آب",
      title: "نبرد ساحل تاریک و قلعه یخی",
      description: "مقایسه هم‌زمان برف، درختان کاج، آب، محیط تاریک و قاب پایین صفحه در یک نما."
    },
    hud_top: {
      category: "رابط بازی",
      title: "نوار بالای صفحه و منابع",
      description: "آیکون‌های طلا، غذا، جمعیت، تاج و جام همراه با قاب سنگی بالای صفحه با کیفیت بالا بازطراحی شده‌اند."
    },
    hud_bottom: {
      category: "رابط بازی",
      title: "پنل پایین صفحه و گوی کریستال",
      description: "حکاکی‌های سنگی، پس‌زمینه چرم، دکمه ساختمان‌ها و گوی کریستال دیگر تار و پیکسلی نیستند."
    }
  },

  friendlyGalleryText: {
    "1": { title: "جزیره و قلعه اصلی", caption: "صخره‌ها، آب شفاف، سایه‌های تمیز و نوارهای فارسی", category: "محیط" },
    "2": { title: "برجک و ساختمان‌ها", caption: "جزئیات سنگ، سقف‌های چوبی و نور طبیعی", category: "قلعه" },
    "3": { title: "دیوارها و سپاهیان", caption: "دیوارهای سنگی تازه و درختان طبیعی در کنار آب", category: "قلعه" },
    "4": { title: "رودخانه و پل سنگی", caption: "شفافیت آب و عمق بافت صخره‌ها از نمای بالا", category: "محیط" },
    "5": { title: "سرزمین تاریک مودرد", caption: "روشنایی متعادل و خوانایی کامل بافت‌های تیره", category: "نبرد" },
    "6": { title: "دژ یخی و کارگاه‌ها", caption: "نمای وسیع از قلعه برفی با حرکت کاملاً روان", category: "قلعه" },
    "7": { title: "معادن در سرزمین برفی", caption: "جزئیات برف، سنگ آهن و کارگاه‌ها از نمای نزدیک", category: "محیط" },
    "8": { title: "ساحل تاریک و یخی", caption: "ترکیب برف، جنگل کاج، دریا و رابط بازی جدید", category: "نبرد" }
  },

  // لیست پشتیبان با همان آدرس‌های دقیق لانچر (فقط اگر دریافت فایل content از سرور ناموفق بود استفاده می‌شود)
  fallbackComparisons: [
    { id: "wall", beforeFile: "cmp3_wall_before.jpg", afterFile: "cmp3_wall_after.jpg", thumbFile: "thumb_cmp3_wall.jpg" },
    { id: "ice_castle", beforeFile: "cmp6_ice_castle_before.jpg", afterFile: "cmp6_ice_castle_after.jpg", thumbFile: "thumb_cmp6_ice_castle.jpg" },
    { id: "island", beforeFile: "cmp1_island_before.jpg", afterFile: "cmp1_island_after.jpg", thumbFile: "thumb_cmp1_island.jpg" },
    { id: "keep", beforeFile: "cmp2_keep_before.jpg", afterFile: "cmp2_keep_after.jpg", thumbFile: "thumb_cmp2_keep.jpg" },
    { id: "bridge", beforeFile: "cmp4_bridge_before.jpg", afterFile: "cmp4_bridge_after.jpg", thumbFile: "thumb_cmp4_bridge.jpg" },
    { id: "dark_base", beforeFile: "cmp5_dark_base_before.jpg", afterFile: "cmp5_dark_base_after.jpg", thumbFile: "thumb_cmp5_dark_base.jpg" },
    { id: "iron_mine", beforeFile: "cmp7_iron_mine_before.jpg", afterFile: "cmp7_iron_mine_after.jpg", thumbFile: "thumb_cmp7_iron_mine.jpg" },
    { id: "battle", beforeFile: "cmp8_battle_before.jpg", afterFile: "cmp8_battle_after.jpg", thumbFile: "thumb_cmp8_battle.jpg" },
    { id: "hud_top", beforeFile: "hud_top_before.jpg", afterFile: "hud_top_after.jpg", thumbFile: "hud_top_after.jpg" },
    { id: "hud_bottom", beforeFile: "hud_bottom_before.jpg", afterFile: "hud_bottom_after.jpg", thumbFile: "hud_bottom_after.jpg" }
  ],

  fallbackGallery: [
    { id: "1", imageFile: "cmp1_island_after.jpg", thumbFile: "thumb_cmp1_island.jpg" },
    { id: "2", imageFile: "cmp2_keep_after.jpg", thumbFile: "thumb_cmp2_keep.jpg" },
    { id: "3", imageFile: "cmp3_wall_after.jpg", thumbFile: "thumb_cmp3_wall.jpg" },
    { id: "4", imageFile: "cmp4_bridge_after.jpg", thumbFile: "thumb_cmp4_bridge.jpg" },
    { id: "5", imageFile: "cmp5_dark_base_after.jpg", thumbFile: "thumb_cmp5_dark_base.jpg" },
    { id: "6", imageFile: "cmp6_ice_castle_after.jpg", thumbFile: "thumb_cmp6_ice_castle.jpg" },
    { id: "7", imageFile: "cmp7_iron_mine_after.jpg", thumbFile: "thumb_cmp7_iron_mine.jpg" },
    { id: "8", imageFile: "cmp8_battle_after.jpg", thumbFile: "thumb_cmp8_battle.jpg" }
  ]
};
