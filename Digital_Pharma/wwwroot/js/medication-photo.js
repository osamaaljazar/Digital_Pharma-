document.querySelectorAll('[data-medication-photo]').forEach(picker => {
    const field = document.getElementById(picker.dataset.target);
    const button = picker.querySelector('.medication-photo-button');
    const dialog = picker.querySelector('dialog');
    const gallery = picker.querySelector('[data-photo-gallery]');
    const camera = picker.querySelector('[data-photo-camera]');
    const status = document.createElement('p');
    status.className = 'medication-photo-status small mb-0';
    status.setAttribute('role', 'status');
    picker.parentElement.after(status);
    field.setAttribute('aria-describedby', status.id = field.id + '-photo-status');

    const mobile = /Android|iPhone|iPad|iPod/i.test(navigator.userAgent) ||
        (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
    dialog.querySelector('[data-photo-option="camera"]').hidden = !mobile;

    button.addEventListener('click', () => {
        if (typeof dialog.showModal === 'function') dialog.showModal();
        else gallery.click();
    });
    dialog.querySelector('[data-photo-close]').addEventListener('click', () => dialog.close());
    dialog.querySelectorAll('[data-photo-option]').forEach(option => {
        option.addEventListener('click', () => {
            dialog.close();
            (option.dataset.photoOption === 'camera' ? camera : gallery).click();
        });
    });

    async function readPhoto(input) {
        const photo = input.files[0];
        input.value = '';
        if (!photo) return;
        if (photo.size > 5 * 1024 * 1024) {
            status.textContent = 'اختر صورة بحجم لا يتجاوز 5 ميغابايت.';
            return;
        }

        button.disabled = true;
        const previousName = field.value;
        status.textContent = 'جارٍ قراءة الصورة…';
        try {
            const body = new FormData();
            body.append('photo', photo);
            const response = await fetch(picker.dataset.url, {
                method: 'POST',
                headers: { 'X-CSRF-TOKEN': document.querySelector('meta[name="csrf-token"]').content },
                body
            });
            if (response.redirected || response.status === 401) {
                status.textContent = 'سجّل الدخول مجددًا لاستخدام قراءة الصور.';
                return;
            }
            if (response.status === 429) {
                status.textContent = 'طلبات كثيرة. انتظر دقيقة ثم حاول مرة أخرى.';
                return;
            }
            const result = await response.json();
            if (!response.ok || !result.name) {
                status.textContent = result.message || 'تعذّرت قراءة الصورة. يمكنك كتابة اسم الدواء.';
                return;
            }
            const applied = field.value === previousName;
            if (applied) {
                field.value = result.name;
                field.dispatchEvent(new Event('input', { bubbles: true }));
            }
            const reading = result.strength ? result.name + '، ' + result.strength : result.name;
            status.textContent = 'قراءة الصورة: ' + reading + (applied ?
                '. طابق النتيجة مع العبوة قبل المتابعة.' : '. راجع الاسم المكتوب في الخانة قبل المتابعة.');
        } catch {
            status.textContent = 'تعذّرت قراءة الصورة. حاول مجددًا أو اكتب اسم الدواء.';
        } finally {
            button.disabled = false;
        }
    }

    [camera, gallery].forEach(input => input.addEventListener('change', () => readPhoto(input)));
});
