/**
 * Release notes — what changed in each ChatBranch version, newest first, shown
 * on /whats-new. The versions must match the server's list in
 * backend-csharp/src/ChatBranch.Domain/Releases.cs exactly (UpdatesTests checks).
 *
 * Versioning: MAJOR.MINOR.PATCH. A patch only fixes things and reaches everyone;
 * a minor adds features (a company's admin may hold them); a major is only ever
 * taken when the admin chooses. When a minor's new feature should wait for the
 * admin's approval, give its change a `feature` key and wrap the UI in
 * useFeature(key) (lib/updates.ts).
 *
 * Write for customers: what they can do now, in plain words. Lead with new
 * features. Bahasa Melayu and 简体中文 are written here too; Manglish shows the
 * English.
 */

export type ChangeKind = 'new' | 'improved' | 'fixed' | 'removed'

export interface Localized {
  en: string
  ms: string
  zh: string
}

export interface ReleaseChange {
  kind: ChangeKind
  text: Localized
  /** Set when the change is a feature a holding company only gets once approved. */
  feature?: string
}

export interface Release {
  version: string
  /** ISO date it shipped. */
  date: string
  title: Localized
  changes: ReleaseChange[]
}

export const RELEASES: Release[] = [
  {
    version: '1.13.1',
    date: '2026-12-29',
    title: { en: 'Connecting an AI app by signing in works again', ms: 'Menyambungkan aplikasi AI dengan log masuk kini berfungsi semula', zh: '通过登录连接 AI 应用已恢复正常' },
    changes: [
      {
        kind: 'fixed',
        text: {
          en: 'Connecting an AI app by signing in now shows the Allow page. Before, it said “This connection cannot be completed”.',
          ms: 'Menyambungkan aplikasi AI dengan log masuk kini memaparkan halaman Benarkan. Sebelum ini, ia menunjukkan ralat bahawa sambungan tidak dapat diselesaikan.',
          zh: '通过登录连接 AI 应用时，现在会正常显示授权页面。此前会提示连接无法完成。',
        },
      },
      {
        kind: 'fixed',
        text: {
          en: 'If you must change your password or set up two-step sign-in while connecting an AI app, you now return to the Allow page afterwards. Before, you landed on the dashboard and the connection was never finished.',
          ms: 'Jika anda perlu menukar kata laluan atau menyediakan log masuk dua langkah semasa menyambungkan aplikasi AI, anda kini kembali ke halaman Benarkan selepas itu. Sebelum ini, anda dibawa ke papan pemuka dan sambungan tidak selesai.',
          zh: '连接 AI 应用时，如果需要先更改密码或设置两步登录，完成后会回到授权页面。此前会跳到仪表板，连接无法完成。',
        },
      },
    ],
  },
  {
    version: '1.13.0',
    date: '2026-12-22',
    title: { en: 'One WhatsApp number shared with your branches', ms: 'Satu nombor WhatsApp dikongsi dengan cawangan anda', zh: '一个 WhatsApp 号码，与分店共用' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'The chat now shows where a message came from when a person didn’t type it: the name of the API key or AI app that sent it, or the journey. When branches share head office’s WhatsApp number, the chat also shows which branch the conversation belongs to.',
          ms: 'Sembang kini menunjukkan dari mana mesej datang apabila bukan ditaip oleh seseorang: nama kunci API atau aplikasi AI yang menghantarnya, atau perjalanan. Apabila cawangan berkongsi nombor WhatsApp ibu pejabat, sembang juga menunjukkan perbualan itu milik cawangan mana.',
          zh: '当消息不是由人工输入时，聊天中会显示它的来源：发送它的 API 密钥或 AI 应用的名称，或对应的客户旅程。当分店共用总部的 WhatsApp 号码时，聊天还会显示该对话属于哪家分店。',
        },
      },
      {
        kind: 'fixed',
        text: {
          en: 'A branch that sends through its head office’s number keeps its own conversations. Before, the conversation moved to head office after the first message and the branch could no longer open it or send again.',
          ms: 'Cawangan yang menghantar melalui nombor ibu pejabat kini mengekalkan perbualannya sendiri. Sebelum ini, perbualan berpindah ke ibu pejabat selepas mesej pertama dan cawangan tidak lagi dapat membukanya atau menghantar semula.',
          zh: '分店通过总部号码发送消息时，对话会保留在分店名下。此前，发送第一条消息后对话会转到总部，分店无法再打开或继续发送。',
        },
      },
      {
        kind: 'fixed',
        text: {
          en: 'A WhatsApp number connected as a managed connection can be deleted from the Channels page, including one that is already disconnected. Its conversations stay.',
          ms: 'Nombor WhatsApp yang disambungkan sebagai sambungan terurus boleh dipadam dari halaman Saluran, termasuk yang sudah terputus. Perbualannya kekal.',
          zh: '以托管连接方式接入的 WhatsApp 号码现在可以在渠道页面删除，包括已断开的号码。其对话会保留。',
        },
      },
    ],
  },
  {
    version: '1.12.0',
    date: '2026-12-17',
    title: { en: 'Drafts on every channel, not only email', ms: 'Draf di setiap saluran, bukan e-mel sahaja', zh: '草稿支持所有渠道，不只是邮件' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'Email drafts are now Message drafts: write drafts for WhatsApp, SMS, Messenger, Instagram, Telegram, LINE, Viber, WeChat, Zalo, TikTok, Douyin and website chat as well as email, then approve and send them together. Each one follows its channel’s own rules, such as WhatsApp’s 24-hour window and opt-outs, and shows why if it can’t be sent. Your existing email drafts are kept as they were.',
          ms: 'Draf e-mel kini Draf mesej: tulis draf untuk WhatsApp, SMS, Messenger, Instagram, Telegram, LINE, Viber, WeChat, Zalo, TikTok, Douyin dan sembang laman web serta e-mel, kemudian luluskan dan hantar bersama. Setiap satu mengikut peraturan salurannya sendiri, seperti tempoh 24 jam WhatsApp dan permintaan berhenti melanggan, dan menunjukkan sebabnya jika tidak dapat dihantar. Draf e-mel sedia ada anda kekal seperti biasa.',
          zh: '“邮件草稿”现已升级为“消息草稿”：除邮件外，还可以为 WhatsApp、短信、Messenger、Instagram、Telegram、LINE、Viber、微信、Zalo、TikTok、抖音和网站聊天撰写草稿，然后一起批准并发送。每条消息都遵循其渠道的规则，例如 WhatsApp 的 24 小时窗口和退订，无法发送时会说明原因。您现有的邮件草稿保持不变。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'A WhatsApp draft can carry an approved template, which is sent instead when the customer hasn’t written in the last 24 hours.',
          ms: 'Draf WhatsApp boleh membawa templat yang diluluskan, yang dihantar sebagai ganti apabila pelanggan tidak menulis dalam 24 jam yang lalu.',
          zh: 'WhatsApp 草稿可以附带一个已批准的模板，当客户在过去 24 小时内没有发消息时，会改为发送该模板。',
        },
      },
    ],
  },
  {
    version: '1.11.0',
    date: '2026-12-17',
    title: { en: 'Email drafts you approve before they go out', ms: 'Draf e-mel yang anda luluskan sebelum dihantar', zh: '先审批再发送的邮件草稿' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'New Email drafts page: emails written ahead of time, by you, an app or the AI, wait here until you approve them. Tick the ones you want (or Select all) and press Approve and send. They go out one by one from your mailbox, and each draft shows whether it was sent or why it failed.',
          ms: 'Halaman Draf e-mel baharu: e-mel yang ditulis lebih awal, oleh anda, aplikasi atau AI, menunggu di sini sehingga anda meluluskannya. Tandakan yang anda mahu (atau Pilih semua) dan tekan Lulus dan hantar. E-mel dihantar satu demi satu dari peti mel anda, dan setiap draf menunjukkan sama ada ia sudah dihantar atau sebab ia gagal.',
          zh: '全新“邮件草稿”页面：由您、应用或 AI 预先写好的邮件会在这里等待您的批准。勾选需要的邮件（或全选），然后点击“批准并发送”。邮件会从您的邮箱逐封发出，每份草稿都会显示是否已发送，或失败的原因。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'Every change to a draft is kept as a version you can go back to, a deleted draft can be restored, and the activity log shows who approved each email. Apps and AI assistants connected through the API or MCP can write drafts but can never send them.',
          ms: 'Setiap perubahan pada draf disimpan sebagai versi yang boleh dikembalikan, draf yang dipadam boleh dipulihkan, dan log aktiviti menunjukkan siapa yang meluluskan setiap e-mel. Aplikasi dan pembantu AI yang disambung melalui API atau MCP boleh menulis draf tetapi tidak boleh menghantarnya.',
          zh: '草稿的每次修改都会保存为可恢复的版本，已删除的草稿可以还原，活动日志会记录每封邮件由谁批准。通过 API 或 MCP 连接的应用和 AI 助手可以撰写草稿，但永远无法发送。',
        },
      },
    ],
  },
  {
    version: '1.10.0',
    date: '2026-12-17',
    title: { en: 'Buy a monthly plan online', ms: 'Beli pelan bulanan dalam talian', zh: '在线购买月度套餐' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'Businesses can now pick Starter, Growth or Pro and pay monthly by card on the Billing page. The plan starts as soon as the payment goes through, renews each month, and can be cancelled or changed at any time. Every payment has a receipt.',
          ms: 'Perniagaan kini boleh memilih Starter, Growth atau Pro dan membayar bulanan dengan kad di halaman Bil. Pelan bermula sebaik sahaja bayaran berjaya, diperbaharui setiap bulan, dan boleh dibatalkan atau ditukar pada bila-bila masa. Setiap bayaran ada resit.',
          zh: '企业现在可以在账单页面选择 Starter、Growth 或 Pro 套餐，并按月刷卡付款。付款成功后套餐立即生效，每月自动续费，可随时取消或更换。每笔付款都有收据。',
        },
      },
      {
        kind: 'improved',
        text: {
          en: 'Signing up from the website now remembers the plan you picked and takes you straight to its payment once you have signed in.',
          ms: 'Mendaftar dari laman web kini mengingati pelan yang anda pilih dan membawa anda terus ke bayarannya selepas anda log masuk.',
          zh: '从网站注册时，系统会记住您选择的套餐，登录后直接带您前往付款。',
        },
      },
    ],
  },
  {
    version: '1.9.4',
    date: '2026-12-17',
    title: { en: 'Set up AI credit top-ups in Settings', ms: 'Sediakan tambah nilai kredit AI dalam Tetapan', zh: '在设置中开启 AI 额度充值' },
    changes: [
      {
        kind: 'improved',
        text: {
          en: 'The platform owner can now turn on online AI credit top-ups from Settings → App & provider keys: paste the Stripe secret key and pick Test or Live. A badge shows whether top-ups are ready, and why not when they are off.',
          ms: 'Pemilik platform kini boleh menghidupkan tambah nilai kredit AI dalam talian dari Tetapan → Kunci aplikasi & penyedia: tampal kunci rahsia Stripe dan pilih Ujian atau Langsung. Lencana menunjukkan sama ada tambah nilai sudah sedia, dan sebabnya jika belum.',
          zh: '平台所有者现在可在“设置 → 应用与服务商密钥”中开启在线 AI 额度充值：粘贴 Stripe 密钥并选择测试或正式模式。徽章会显示充值是否已就绪，未就绪时说明原因。',
        },
      },
    ],
  },
  {
    version: '1.9.3',
    date: '2026-12-16',
    title: { en: 'Safer AI voice calls', ms: 'Panggilan suara AI lebih selamat', zh: 'AI 语音通话更安全' },
    changes: [
      {
        kind: 'fixed',
        text: {
          en: 'The AI voice-call service now uses newer versions of its speech-detection parts, which closes a security warning. Calls work as before.',
          ms: 'Perkhidmatan panggilan suara AI kini menggunakan versi baharu bahagian pengesan pertuturannya, yang menutup satu amaran keselamatan. Panggilan berfungsi seperti biasa.',
          zh: 'AI 语音通话服务现已使用较新版本的语音检测组件，消除了一项安全警告。通话照常运作。',
        },
      },
    ],
  },
  {
    version: '1.9.2',
    date: '2026-12-15',
    title: { en: 'Notes don’t crowd out messages', ms: 'Nota tidak menolak mesej', zh: '备注不再挤占消息' },
    changes: [
      {
        kind: 'fixed',
        text: {
          en: 'A chat with many private notes now shows a full page of customer messages. Notes no longer use up the page, so you need “Load earlier messages” less often.',
          ms: 'Sembang yang mempunyai banyak nota peribadi kini menunjukkan satu halaman penuh mesej pelanggan. Nota tidak lagi menggunakan ruang halaman, jadi anda kurang perlu klik “Muatkan mesej terdahulu”.',
          zh: '含有大量内部备注的聊天现在会显示整页客户消息。备注不再占用页面名额，因此无需频繁点击“加载更早的消息”。',
        },
      },
    ],
  },
  {
    version: '1.9.1',
    date: '2026-12-15',
    title: { en: 'Private notes tucked away', ms: 'Nota peribadi disembunyikan', zh: '内部备注默认隐藏' },
    changes: [
      {
        kind: 'improved',
        text: {
          en: 'Private notes no longer fill the conversation. They stay hidden until you click “Show private notes” at the top of the chat, and the button shows how many there are.',
          ms: 'Nota peribadi tidak lagi memenuhi perbualan. Ia kekal tersembunyi sehingga anda klik “Tunjuk nota peribadi” di bahagian atas sembang, dan butang itu menunjukkan bilangannya.',
          zh: '内部备注不再占满对话。点击聊天顶部的“显示内部备注”后才会显示，按钮上会标出备注数量。',
        },
      },
    ],
  },
  {
    version: '1.9.0',
    date: '2026-12-15',
    title: { en: 'Plans with limits', ms: 'Pelan dengan had', zh: '带限额的套餐' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'A price plan can now carry limits: how many channels, staff logins and branches a company may have, how many AI replies a month it gets, and whether bookings, journeys, AI voice calls and API / MCP access are included. A company billed by usage has no limits, as before.',
          ms: 'Pelan harga kini boleh membawa had: berapa banyak saluran, log masuk kakitangan dan cawangan yang boleh dimiliki sesebuah syarikat, berapa banyak balasan AI sebulan yang diperoleh, dan sama ada tempahan, perjalanan, panggilan suara AI serta akses API / MCP disertakan. Syarikat yang dibilkan mengikut penggunaan tidak mempunyai had, seperti sebelum ini.',
          zh: '价格套餐现在可以带有限额：公司可拥有多少个渠道、员工登录和分支，每月可获得多少条 AI 回复，以及是否包含预约、客户旅程、AI 语音通话和 API / MCP 访问。按用量计费的公司与以前一样没有限额。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'When a company reaches a limit, ChatBranch says so plainly and points to Billing, instead of failing. Things already set up keep working: limits only stop something new from being added.',
          ms: 'Apabila sesebuah syarikat mencapai had, ChatBranch memberitahunya dengan jelas dan menunjukkan halaman Bil, bukannya gagal. Apa yang sudah disediakan terus berfungsi: had hanya menghalang sesuatu yang baharu daripada ditambah.',
          zh: '当公司达到限额时，ChatBranch 会清楚地说明并指向账单页面，而不是直接失败。已设置好的内容继续正常工作：限额只会阻止新增内容。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'Billing managers can give one company its own limits, or no limits at all, under Settings → AI billing. Channels, Users and the Billing page show how much of the plan is used.',
          ms: 'Pengurus bil boleh memberi sesebuah syarikat had tersendiri, atau tiada had langsung, di Tetapan → Bil AI. Halaman Saluran, Pengguna dan Bil menunjukkan berapa banyak pelan telah digunakan.',
          zh: '账单管理员可以在 设置 → AI 计费 中为某家公司设定专属限额，或完全不设限额。渠道、用户和账单页面会显示套餐的使用情况。',
        },
      },
    ],
  },
  {
    version: '1.8.2',
    date: '2026-12-15',
    title: { en: 'Connected accounts stay connected', ms: 'Akaun yang disambung kekal bersambung', zh: '已连接的账号保持连接' },
    changes: [
      {
        kind: 'fixed',
        text: {
          en: 'An Instagram, Messenger or other connected account that you move to another group in the connection service now keeps its inbox instead of showing as disconnected.',
          ms: 'Akaun Instagram, Messenger atau akaun lain yang disambung dan anda pindahkan ke kumpulan lain dalam perkhidmatan sambungan kini mengekalkan peti masuknya dan tidak lagi dipaparkan sebagai terputus.',
          zh: '在连接服务中被移到另一个分组的 Instagram、Messenger 或其他已连接账号，现在会保留其收件箱，而不会显示为已断开。',
        },
      },
      {
        kind: 'fixed',
        text: {
          en: 'You can now delete an inbox whose connected account was already removed. Before, the delete was refused.',
          ms: 'Anda kini boleh memadam peti masuk yang akaun sambungannya telah dibuang. Sebelum ini, pemadaman itu ditolak.',
          zh: '现在可以删除其连接账号已被移除的收件箱。以前，这种删除会被拒绝。',
        },
      },
    ],
  },
  {
    version: '1.8.1',
    date: '2026-12-15',
    title: { en: 'White-label connect fix', ms: 'Pembetulan sambungan berlabel putih', zh: '白标连接修复' },
    changes: [
      {
        kind: 'fixed',
        text: {
          en: 'Saving a brand name for white-label connect without a logo or colour now reaches the connect screen.',
          ms: 'Menyimpan nama jenama untuk sambungan berlabel putih tanpa logo atau warna kini sampai ke skrin sambungan.',
          zh: '为白标连接保存品牌名称时，即使没有标志或颜色，现在也能正确显示在连接页面上。',
        },
      },
    ],
  },
  {
    version: '1.8.0',
    date: '2026-12-15',
    title: { en: 'Connect accounts under your own brand', ms: 'Sambungkan akaun di bawah jenama anda sendiri', zh: '以您自己的品牌连接账号' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'White-label connect: when your customers connect Instagram, Messenger or TikTok, they can see only your brand. Turn it on in Settings → App & provider keys. You can also use your own connect domain and your own Meta or TikTok app.',
          ms: 'Sambungan berlabel putih: apabila pelanggan anda menyambungkan Instagram, Messenger atau TikTok, mereka hanya melihat jenama anda. Hidupkannya dalam Tetapan → Kunci apl & penyedia. Anda juga boleh menggunakan domain sambungan dan apl Meta atau TikTok anda sendiri.',
          zh: '白标连接：客户连接 Instagram、Messenger 或 TikTok 时，只会看到您的品牌。请在「设置 → 应用与服务商密钥」中开启。您也可以使用自己的连接域名，以及自己的 Meta 或 TikTok 应用。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'TikTok direct messages can now be connected as a managed connection, and they arrive in Chats like any other inbox. TikTok lets a business reply only, within 48 hours.',
          ms: 'Mesej terus TikTok kini boleh disambungkan sebagai sambungan terurus, dan ia masuk ke Sembang seperti peti masuk lain. TikTok hanya membenarkan perniagaan membalas, dalam masa 48 jam.',
          zh: 'TikTok 私信现在可以作为托管连接接入，并像其他收件箱一样进入聊天。TikTok 只允许商家在 48 小时内回复。',
        },
      },
    ],
  },
  {
    version: '1.7.0',
    date: '2026-12-14',
    title: { en: 'A new app icon', ms: 'Ikon aplikasi baharu', zh: '全新的应用图标' },
    changes: [
      {
        kind: 'improved',
        text: {
          en: 'ChatBranch has a new icon: the tree with chat bubbles for leaves. It shows in the browser tab and on your phone\'s Home Screen. On an iPhone, remove ChatBranch from the Home Screen and add it again to see it.',
          ms: 'ChatBranch mempunyai ikon baharu: pokok dengan gelembung sembang sebagai daunnya. Ia dipaparkan pada tab pelayar dan Skrin Utama telefon anda. Pada iPhone, buang ChatBranch dari Skrin Utama dan tambahkannya semula untuk melihatnya.',
          zh: 'ChatBranch 换上了新图标：一棵以聊天气泡为叶子的树。它会显示在浏览器标签页和手机主屏幕上。在 iPhone 上，请先从主屏幕移除 ChatBranch，再重新添加，即可看到新图标。',
        },
      },
    ],
  },
  {
    version: '1.6.0',
    date: '2026-12-11',
    title: { en: 'Sign up on your own', ms: 'Daftar sendiri', zh: '自助注册' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'New companies can create their own account from the sign-in page: enter the company, a username and an email, then choose a password from the emailed link. Each sign-up gets its own company and admin. Switch it on in Settings → Security.',
          ms: 'Syarikat baharu boleh mencipta akaun sendiri dari halaman log masuk: masukkan syarikat, nama pengguna dan e-mel, kemudian pilih kata laluan melalui pautan dalam e-mel. Setiap pendaftaran mendapat syarikat dan pentadbirnya sendiri. Hidupkannya dalam Tetapan → Keselamatan.',
          zh: '新公司可以在登录页自行创建账号：填写公司、用户名和邮箱，然后通过邮件中的链接设置密码。每次注册都会得到独立的公司和管理员。在“设置 → 安全”中开启。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'Each company that signs up starts with a monthly AI spending cap you choose (20 by default).',
          ms: 'Setiap syarikat yang mendaftar bermula dengan had perbelanjaan AI bulanan yang anda pilih (20 secara lalai).',
          zh: '每家自助注册的公司都会有您设定的每月 AI 消费上限（默认 20）。',
        },
      },
    ],
  },
  {
    version: '1.5.0',
    date: '2026-11-20',
    title: { en: 'Channel access by role', ms: 'Akses saluran mengikut peranan', zh: '按角色设置渠道访问权限' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'Limit a role to some channels and how each is connected, for example SMS and official WhatsApp numbers only, never QR. Set it in Permissions → a role → Channel access.',
          ms: 'Hadkan sesuatu peranan kepada saluran tertentu dan cara setiap satu disambungkan, contohnya SMS dan nombor WhatsApp rasmi sahaja, tanpa QR. Tetapkannya dalam Kebenaran → peranan → Akses saluran.',
          zh: '可将角色限定于部分渠道及其连接方式，例如只允许短信和官方 WhatsApp 号码，不允许扫码连接。在“权限 → 角色 → 渠道访问权限”中设置。',
        },
      },
      {
        kind: 'improved',
        text: {
          en: 'The Channels page greys out what your role can’t add and tells you why.',
          ms: 'Halaman Saluran memudarkan apa yang tidak boleh ditambah oleh peranan anda dan menerangkan sebabnya.',
          zh: '“渠道”页面会将您的角色无法添加的项目显示为灰色，并说明原因。',
        },
      },
    ],
  },
  {
    version: '1.4.0',
    date: '2026-11-17',
    title: { en: 'Versions and What’s new', ms: 'Versi dan Apa yang baharu', zh: '版本与新功能' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'This What’s new page: every version’s new features, improvements and fixes in one place.',
          ms: 'Halaman Apa yang baharu ini: ciri baharu, penambahbaikan dan pembetulan setiap versi di satu tempat.',
          zh: '“新功能”页面：每个版本的新功能、改进和修复，一目了然。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'Admins choose how their company updates: take new features automatically, or hold them until you approve. Fixes always arrive.',
          ms: 'Pentadbir memilih cara syarikat dikemas kini: terima ciri baharu secara automatik, atau tahan sehingga anda luluskan. Pembetulan sentiasa diterima.',
          zh: '管理员可选择公司的更新方式：自动获取新功能，或在您批准前暂缓。修复始终会自动更新。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'When a new major version arrives, your company can stay on the version it knows until you decide to move.',
          ms: 'Apabila versi utama baharu tiba, syarikat anda boleh kekal pada versi yang biasa digunakan sehingga anda memutuskan untuk beralih.',
          zh: '推出新的主要版本时，您的公司可以继续使用熟悉的版本，直到您决定升级。',
        },
      },
    ],
  },
  {
    version: '1.3.0',
    date: '2026-11-17',
    title: { en: 'Access, help and new looks', ms: 'Akses, bantuan dan rupa baharu', zh: '权限、帮助与新外观' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'Choose which channel accounts each person can use, so a teammate only sees the numbers and inboxes they work on.',
          ms: 'Pilih akaun saluran yang boleh digunakan oleh setiap orang, supaya rakan sepasukan hanya melihat nombor dan peti masuk yang mereka uruskan.',
          zh: '可为每位成员指定可用的渠道账号，让同事只看到自己负责的号码和收件箱。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'Four new themes in Settings → Appearance: Pixel Paper, Risograph, Lacquer and Clay, each in light and dark.',
          ms: 'Empat tema baharu dalam Tetapan → Penampilan: Kertas Piksel, Risograf, Lakuer dan Tanah Liat, setiap satu dalam mod cerah dan gelap.',
          zh: '“设置 → 外观”新增四款主题：像素纸、孔版印刷、漆器和黏土，均提供浅色与深色模式。',
        },
      },
      {
        kind: 'improved',
        text: {
          en: 'The Help Center is public and easy to find from search engines and AI assistants.',
          ms: 'Pusat Bantuan kini terbuka kepada umum dan mudah dicari melalui enjin carian dan pembantu AI.',
          zh: '帮助中心现已公开，可通过搜索引擎和 AI 助手轻松找到。',
        },
      },
    ],
  },
  {
    version: '1.2.0',
    date: '2026-11-10',
    title: { en: 'Groups and easier connections', ms: 'Kumpulan dan sambungan lebih mudah', zh: '群聊与更简单的连接' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'Group chats: WhatsApp, Telegram and LINE groups arrive in your inbox, with each sender’s name.',
          ms: 'Sembang kumpulan: kumpulan WhatsApp, Telegram dan LINE masuk ke peti masuk anda, lengkap dengan nama setiap pengirim.',
          zh: '群聊：WhatsApp、Telegram 和 LINE 群组消息进入收件箱，并显示每位发送者的名字。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'Managed connections: connect WhatsApp, Messenger, Instagram, Telegram and SMS by signing in, without any developer setup.',
          ms: 'Sambungan terurus: sambungkan WhatsApp, Messenger, Instagram, Telegram dan SMS dengan log masuk sahaja, tanpa persediaan pembangun.',
          zh: '托管连接：只需登录即可连接 WhatsApp、Messenger、Instagram、Telegram 和短信，无需开发者设置。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'Voice cloning: record a few samples and your AI calls customers in that voice.',
          ms: 'Klon suara: rakam beberapa sampel dan AI anda menelefon pelanggan dengan suara itu.',
          zh: '声音克隆：录制几段样本，AI 就能用这个声音给客户打电话。',
        },
      },
      {
        kind: 'improved',
        text: {
          en: 'Channels shows one card per connected account, with its inbox and settings together.',
          ms: 'Saluran memaparkan satu kad bagi setiap akaun yang disambungkan, dengan peti masuk dan tetapannya bersama.',
          zh: '“渠道”页面为每个已连接账号显示一张卡片，收件箱与设置集中在一起。',
        },
      },
    ],
  },
  {
    version: '1.1.0',
    date: '2026-10-30',
    title: { en: 'Marketplace chats and voice notes', ms: 'Sembang pasaran dan nota suara', zh: '电商聊天与语音消息' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'Shopee, Lazada and TikTok Shop buyer chats in the same inbox as your other conversations.',
          ms: 'Sembang pembeli Shopee, Lazada dan TikTok Shop dalam peti masuk yang sama dengan perbualan lain anda.',
          zh: 'Shopee、Lazada 和 TikTok Shop 买家聊天与其他对话汇集在同一个收件箱。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'WhatsApp: send voice notes, delete a message for everyone, and edit a message you sent.',
          ms: 'WhatsApp: hantar nota suara, padam mesej untuk semua orang, dan sunting mesej yang telah dihantar.',
          zh: 'WhatsApp：可发送语音消息、为所有人删除消息，以及编辑已发送的消息。',
        },
      },
    ],
  },
  {
    version: '1.0.0',
    date: '2026-10-09',
    title: { en: 'The new ChatBranch', ms: 'ChatBranch baharu', zh: '全新 ChatBranch' },
    changes: [
      {
        kind: 'new',
        text: {
          en: 'One inbox for WhatsApp, Messenger, Instagram, Telegram, email, website chat, LINE, Viber, SMS, WeChat, Zalo and more.',
          ms: 'Satu peti masuk untuk WhatsApp, Messenger, Instagram, Telegram, e-mel, sembang laman web, LINE, Viber, SMS, WeChat, Zalo dan banyak lagi.',
          zh: '一个收件箱汇集 WhatsApp、Messenger、Instagram、Telegram、电子邮件、网站聊天、LINE、Viber、短信、微信、Zalo 等渠道。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'AI replies with an on/off switch and a schedule. It hands the chat to a person when needed, and those chats wait in Needs human.',
          ms: 'Balasan AI dengan suis hidup/mati dan jadual. Ia menyerahkan sembang kepada manusia apabila perlu, dan sembang itu menunggu dalam Perlu manusia.',
          zh: 'AI 自动回复，可一键开关并设置时间表；需要时会转交给真人，这些对话会在“需人工处理”中等候。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'The AI learns from your thumbs up and down, and from the documents you upload.',
          ms: 'AI belajar daripada penilaian suka dan tidak suka anda, serta daripada dokumen yang anda muat naik.',
          zh: 'AI 会从您的点赞、点踩以及上传的文档中学习。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'Bookings: the AI checks your calendar and books appointments for customers.',
          ms: 'Tempahan: AI menyemak kalendar anda dan menempah janji temu untuk pelanggan.',
          zh: '预约：AI 会查看您的日历并为客户预约时间。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'Journeys: follow up with customers over days, with your own conditions or “Let AI decide”.',
          ms: 'Perjalanan: susuli pelanggan selama beberapa hari, dengan syarat anda sendiri atau “Biar AI tentukan”.',
          zh: '客户旅程：在数天内持续跟进客户，可设定条件或选择“让 AI 决定”。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'AI playground: chat with your AI as if you were a customer before it talks to real people.',
          ms: 'Ruang uji AI: bersembang dengan AI anda seolah-olah anda pelanggan sebelum ia bercakap dengan orang sebenar.',
          zh: 'AI 试验场：在 AI 面对真实客户前，先以客户身份与它对话。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'Ask ChatBranch: an assistant that can do anything the dashboard does, and remembers your conversations with it.',
          ms: 'Tanya ChatBranch: pembantu yang boleh melakukan apa sahaja yang papan pemuka boleh lakukan, dan mengingati perbualan anda dengannya.',
          zh: '问问 ChatBranch：可完成控制台所有操作的助手，并会记住您与它的对话。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'The dashboard speaks English, Bahasa Melayu and 简体中文.',
          ms: 'Papan pemuka tersedia dalam bahasa Inggeris, Bahasa Melayu dan 简体中文.',
          zh: '控制台支持英语、马来语和简体中文。',
        },
      },
      {
        kind: 'new',
        text: {
          en: 'Contacts: one person across all their channels, invite links, and importing your contact book.',
          ms: 'Kenalan: satu individu merentas semua saluran mereka, pautan jemputan, dan import buku kenalan anda.',
          zh: '联系人：同一位客户的所有渠道合而为一，支持邀请链接和导入通讯录。',
        },
      },
      {
        kind: 'improved',
        text: {
          en: 'Send files on every channel that allows them, and customers see “typing…” on Messenger, Instagram and Telegram.',
          ms: 'Hantar fail pada setiap saluran yang membenarkannya, dan pelanggan melihat “sedang menaip…” di Messenger, Instagram dan Telegram.',
          zh: '所有支持的渠道均可发送文件，客户在 Messenger、Instagram 和 Telegram 上会看到“正在输入…”。',
        },
      },
    ],
  },
]

/** The version that introduced a gated feature (see `feature` above), or null. */
export function featureVersion(key: string): string | null {
  for (const r of RELEASES) if (r.changes.some((c) => c.feature === key)) return r.version
  return null
}
