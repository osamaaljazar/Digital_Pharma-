(() => {
    const azureUrl = document.querySelector('meta[name="azure-reading-url"]')?.content;
    const csrf = document.querySelector('meta[name="csrf-token"]')?.content;
    const supported = Boolean(azureUrl && csrf);
    const preferenceKey = 'digital-pharma-reading';
    const speeds = [1, 1.25, 1.5, 1.75, 2];
    const preferences = { enabled: false, rate: 1 };
    try {
        const saved = JSON.parse(localStorage.getItem(preferenceKey));
        preferences.enabled = saved?.enabled === true;
        if (speeds.includes(saved?.rate)) preferences.rate = saved.rate;
    } catch { /* Preferences remain available for this visit. */ }

    const root = document.documentElement;
    let session = null;

    function save() {
        try { localStorage.setItem(preferenceKey, JSON.stringify(preferences)); } catch { /* Optional storage. */ }
    }

    const spokenMedicalTerms = new Map(Object.entries({
        "جرعة": "جُرْعَة",
        "جرعات": "جُرْعَات",
        "نزيف": "نَزِيف",
        "نزف": "نَزْف",
        "خطر": "خَطَر",
        "حذر": "حَذَر",
        "تحذير": "تَحْذِير",
        "تحذيرات": "تَحْذِيرَات",
        "دواء": "دَوَاء",
        "أدوية": "أَدْوِيَة",
        "دوائي": "دَوَائِيّ",
        "تداخل": "تَدَاخُل",
        "تداخلات": "تَدَاخُلَات",
        "تعارض": "تَعَارُض",
        "محتمل": "مُحْتَمَل",
        "محتملة": "مُحْتَمَلَة",
        "خطير": "خَطِير",
        "شديد": "شَدِيد",
        "شديدة": "شَدِيدَة",
        "خفيف": "خَفِيف",
        "خفيفة": "خَفِيفَة",
        "متوسط": "مُتَوَسِّط",
        "متوسطة": "مُتَوَسِّطَة",
        "عالية": "عَالِيَة",
        "كثيرة": "كَثِيرَة",
        "ممنوع": "مَمْنُوع",
        "تماما": "تَمَامًا",
        "تماماً": "تَمَامًا",
        "مرض": "مَرَض",
        "مرضى": "مَرْضَى",
        "مريض": "مَرِيض",
        "حساسية": "حَسَاسِيَّة",
        "حساسيات": "حَسَاسِيَّات",
        "تحسسي": "تَحَسُّسِيّ",
        "تفاعل": "تَفَاعُل",
        "آثار": "آثَار",
        "جانبية": "جَانِبِيَّة",
        "يحتوي": "يَحْتَوِي",
        "استخدام": "اسْتِخْدَام",
        "استخدامات": "اسْتِخْدَامَات",
        "طبي": "طِبِّيّ",
        "طبية": "طِبِّيَّة",
        "وقائي": "وِقَائِيّ",
        "وقاية": "وِقَايَة",
        "علاج": "عِلَاج",
        "علاجي": "عِلَاجِيّ",
        "مضاد": "مُضَادّ",
        "مضادات": "مُضَادَّات",
        "منتظم": "مُنْتَظِم",
        "متكرر": "مُتَكَرِّر",
        "متكررة": "مُتَكَرِّرَة",
        "نشط": "نَشِط",
        "نشطة": "نَشِطَة",
        "جراحة": "جِرَاحَة",
        "جراحية": "جِرَاحِيَّة",
        "عمليات": "عَمَلِيَّات",
        "إعادة": "إِعَادَة",
        "طريق": "طَرِيق",
        "التدوير": "التَّدْوِير",
        "منع": "مَنْع",
        "الحمل": "الحَمْل",
        "رضاعة": "رَضَاعَة",
        "وصفة": "وَصْفَة",
        "نشرة": "نَشْرَة",
        "مادة": "مَادَّة",
        "فعالة": "فَعَّالَة",
        "فحص": "فَحْص",
        "مراجعة": "مُرَاجَعَة",
        "مخزون": "مَخْزُون",
        "الصلاحية": "الصَّلَاحِيَّة",
        "مليلتر": "مِلِّيلِتْر",
        "مليغرام": "مِلِّيغْرَام",
        "ميكروغرام": "مِيكْرُوغْرَام",
        "غرام": "غِرَام"
    }));

    function shapeMedicalTerm(word) {
        const direct = spokenMedicalTerms.get(word);
        if (direct) return direct;
        const prefixes = /^(وال|فال|بال|كال|لل|ال|و|ف|ب|ل)(.+)$/u.exec(word);
        if (!prefixes) return word;
        const [, prefix, term] = prefixes;
        const shaped = spokenMedicalTerms.get(term);
        if (!shaped) return word;
        // Add the article's sun-letter shadda without changing the written word.
        const assimilated = /[تثدذرزسشصضطظلن]/u.test(shaped[0]);
        return prefix + ((prefix.endsWith('ال') || prefix === 'لل') && assimilated &&
            !shaped.startsWith(shaped[0] + 'ّ') ? shaped[0] + 'ّ' + shaped.slice(1) : shaped);
    }

    // These pronunciations apply only to speech; the card keeps the original medicine name.
    const spokenDrugNames = {
        'panadol pm': 'بَانَادُول بِي إِم',
        'panadol': 'بَانَادُول',
        'warfarin': 'وَارْفَارِين',
        'metformin': 'مِيتْفُورْمِين',
        'aspirin': 'أَسْبِيرِين',
        'lisinopril': 'لِيسِينُوبْرِيل',
        'paracetamol': 'بَارَاسِيتَامُول',
        'acetaminophen': 'أَسِيتَامِينُوفِين'
    };

    function withoutDecorativeSymbols(text) {
        return text.replace(/[#*0-9]\uFE0F?\u20E3|[\p{Extended_Pictographic}\p{Emoji_Modifier}\p{Regional_Indicator}\u200D\uFE0E\uFE0F\u{E0020}-\u{E007F}]/gu, ' ');
    }

    function arabicSpeechText(text) {
        return withoutDecorativeSymbols(text)
            .replace(/\b(?:Panadol\s+PM|Panadol|Warfarin|Metformin|Aspirin|Lisinopril|Paracetamol|Acetaminophen)\b/gi,
                name => spokenDrugNames[name.toLowerCase().replace(/\s+/g, ' ')])
            .replace(/(\d{1,2}):(\d{2})\s*(AM|PM)\b/gi, (_, hour, minute, period) => {
                const minutes = Number(minute) === 0 ? '' : ' و' + Number(minute) + ' دقيقة';
                return 'الساعة ' + Number(hour) + minutes + (period.toUpperCase() === 'AM' ? ' صباحًا' : ' مساءً');
            })
            .replace(/(\p{Nd})\s*(mcg|µg|mg|ml|g)\b/giu, (_, digit, unit) =>
                digit + ' ' + ({mcg:'ميكروغرام', 'µg':'ميكروغرام', 'μg':'ميكروغرام', mg:'مليغرام', ml:'مليلتر', g:'غرام'})[unit.toLowerCase()])
            .replace(/(\p{Nd})[.٫](?=\p{Nd})/gu, '$1 فاصلة ')
            .replace(/\s+[·•]\s+/g, '، ')
            .replace(/[\p{L}\p{M}\p{Nd}]+/gu, shapeMedicalTerm);
    }

    function makeButton(label, icon) {
        const button = document.createElement('button');
        button.type = 'button';
        setButton(button, label, icon);
        return button;
    }

    function setButton(button, label, icon) {
        button.setAttribute('aria-label', label);
        button.title = label;
        const graphic = document.createElement('i');
        graphic.className = 'fa-solid ' + icon;
        graphic.setAttribute('aria-hidden', 'true');
        button.replaceChildren(graphic);
    }

    const player = document.createElement('aside');
    player.className = 'reading-player';
    player.hidden = true;
    player.setAttribute('aria-label', 'مشغّل القراءة الصوتية');
    const caption = document.createElement('div');
    caption.className = 'reading-player-caption';
    const title = document.createElement('strong');
    const status = document.createElement('span');
    status.setAttribute('role', 'status');
    caption.append(title, status);
    const pause = makeButton('إيقاف مؤقت', 'fa-pause');
    const close = makeButton('إيقاف القراءة وإغلاق المشغّل', 'fa-xmark');
    const rate = document.createElement('select');
    rate.dir = 'ltr';
    rate.setAttribute('aria-label', 'سرعة القراءة');
    speeds.forEach(speed => rate.add(new Option(speed + '×', speed)));
    rate.value = preferences.rate;
    rate.addEventListener('change', () => {
        preferences.rate = Number(rate.value);
        save();
        if (session?.audio) session.audio.playbackRate = preferences.rate;
    });
    player.append(caption, rate, pause, close);
    document.body.append(player);

    function stop(returnFocus = false) {
        const opener = session?.button;
        const active = session;
        session = null;
        active?.request?.abort();
        if (active?.audio) {
            active.audio.pause();
            active.audio.removeAttribute('src');
            active.audio.load();
        }
        if (active?.audioUrl) URL.revokeObjectURL(active.audioUrl);
        active?.card.classList.remove('reading-playing');
        player.hidden = true;
        if (returnFocus && opener?.isConnected) opener.focus();
    }

    function segments(card) {
        const chunks = [];
        const walker = document.createTreeWalker(card, NodeFilter.SHOW_TEXT);
        const ignored = 'button, form, input, select, textarea, nav, a, script, style, i.fa-solid, i.fa-regular, svg, .card-actions, .med-actions, [hidden], [aria-hidden="true"]';
        for (let node = walker.nextNode(); node; node = walker.nextNode()) {
            if (!node.textContent.trim() || node.parentElement.closest(ignored)) continue;
            let block = node.parentElement;
            while (block !== card && getComputedStyle(block).display.startsWith('inline')) block = block.parentElement;
            const previous = chunks.at(-1);
            if (previous?.block === block) previous.text += " " + node.textContent;
            else chunks.push({ block, text: node.textContent });
        }
        return chunks.map(({block, text}) => ({block, text: text.replace(/\s+/g, ' ').trim()}))
            .filter(part => withoutDecorativeSymbols(part.text).trim());
    }

    function updatePlayer() {
        setButton(pause, session.paused ? 'استئناف القراءة' : 'إيقاف مؤقت', session.paused ? 'fa-play' : 'fa-pause');
        pause.disabled = !session.audio;
        session.card.classList.toggle('reading-playing', !session.paused);
        status.textContent = session.paused ? 'متوقفة مؤقتًا' : 'جارٍ القراءة';
    }

    async function speakWithAzure(current) {
        current.request = new AbortController();
        pause.disabled = true;
        status.textContent = 'جارٍ تجهيز الصوت…';
        try {
            const text = current.parts.map(part => arabicSpeechText(part.text)).join('. ');
            if (text.length > 6000) throw new Error('Speech request too long');
            const response = await fetch(azureUrl, {
                method: 'POST',
                credentials: 'same-origin',
                headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrf },
                body: JSON.stringify({ text }),
                signal: current.request.signal
            });
            if (!response.ok || !response.headers.get('Content-Type')?.startsWith('audio/')) throw new Error('Speech unavailable');
            const audio = await response.blob();
            if (session !== current) return;
            current.audioUrl = URL.createObjectURL(audio);
            current.audio = new Audio(current.audioUrl);
            current.audio.playbackRate = preferences.rate;
            current.audio.addEventListener('ended', () => {
                if (session === current) stop(player.contains(document.activeElement));
            });
            current.audio.addEventListener('error', () => {
                if (session === current) {
                    current.card.classList.remove('reading-playing');
                    pause.disabled = true;
                    status.textContent = 'تعذّر تشغيل الصوت.';
                }
            });
            await current.audio.play();
            if (session === current) updatePlayer();
        } catch {
            if (session !== current) return;
            if (current.audio) {
                current.paused = true;
                updatePlayer();
                return;
            }
            status.textContent = 'تعذّرت القراءة الصوتية. حاول مرة أخرى.';
        }
    }

    function cardTitle(card) {
        return card.dataset.speechTitle || card.querySelector('h2,h3,h4,.ic-title,.ai-label,.ac-title,.sev-title,.ac2-label,.oc-title,.pc-drugs,.allergy-card-header strong')?.textContent.trim();
    }

    function start(card, button) {
        if (session?.card === card) { stop(true); return; }
        const parts = segments(card);
        if (!parts.length) return;
        stop();
        session = {card, button, parts, paused:false};
        title.textContent = cardTitle(card) || 'قراءة التنبيه';
        player.hidden = false;
        speakWithAzure(session);
    }

    pause.addEventListener('click', async () => {
        if (session?.audio) {
            const current = session;
            if (current.audio.paused) {
                try { await current.audio.play(); }
                catch { if (session === current) status.textContent = 'تعذّر تشغيل الصوت.'; return; }
            } else current.audio.pause();
            if (session === current) {
                current.paused = current.audio.paused;
                updatePlayer();
            }
            return;
        }
    });
    close.addEventListener('click', () => stop(true));
    window.addEventListener('pagehide', () => stop());

    function installSpeakers() {
        if (!supported || !preferences.enabled) return;
        document.querySelectorAll('[data-speech-card]:not([data-speech-ready])').forEach(card => {
            const name = cardTitle(card);
            const button = makeButton(name ? 'قراءة ' + name : 'قراءة هذه البطاقة', 'fa-volume-high');
            button.className = 'reading-speaker';
            button.addEventListener('click', () => start(card, button));
            card.dataset.speechReady = '';
            card.prepend(button);
        });
    }

    function applyEnabled() {
        root.classList.toggle('reading-enabled', supported && preferences.enabled);
        if (preferences.enabled) installSpeakers();
        else stop();
    }

    document.querySelectorAll('[data-reading-settings]').forEach(settings => {
        const toggle = settings.querySelector('[data-reading-enabled]');
        const unavailable = settings.querySelector('.reading-unavailable');
        toggle.checked = supported && preferences.enabled;
        toggle.disabled = !supported;
        if (!supported) {
            unavailable.hidden = false;
            unavailable.textContent = 'القراءة الصوتية غير متاحة حاليًا.';
            return;
        }

        toggle.addEventListener('change', () => {
            preferences.enabled = toggle.checked;
                save();
            applyEnabled();
        });
    });
    document.addEventListener('reading:content-added', installSpeakers);
    applyEnabled();
})();
