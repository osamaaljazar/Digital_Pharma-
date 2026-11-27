(() => {
    const key = 'digital-pharma-font-size';
    const contrastKey = 'digital-pharma-high-contrast';
    const sizes = [100, 115, 130, 150, 165, 180, 200];
    let size = 100;
    let highContrast = false;
    try {
        const saved = Number(localStorage.getItem(key));
        if (saved >= 100 && saved <= 200) {
            size = sizes.reduce((closest, option) => Math.abs(option - saved) < Math.abs(closest - saved) ? option : closest);
        }
        highContrast = localStorage.getItem(contrastKey) === 'true';
    } catch {
        // The control still works during this visit when storage is unavailable.
    }

    function applySize() {
        document.documentElement.style.fontSize = size === 100 ? '' : size + '%';
    }

    function applyContrast() {
        document.documentElement.classList.toggle('high-contrast', highContrast);
    }

    applySize();
    applyContrast();

    document.addEventListener('DOMContentLoaded', () => {
        const authPanel = document.querySelector('.font-size-auth');
        if (authPanel) {
            document.addEventListener('click', event => {
                if (authPanel.open && !event.target.closest('.font-size-auth summary, .font-size-auth .font-size-control')) {
                    authPanel.open = false;
                }
            });
        }

        document.querySelectorAll('[data-contrast-toggle]').forEach(control => {
            control.checked = highContrast;
            control.addEventListener('change', () => {
                highContrast = control.checked;
                applyContrast();
                try { localStorage.setItem(contrastKey, String(highContrast)); } catch { /* Optional storage. */ }
            });
        });

        document.querySelectorAll('[data-font-size-control]').forEach(control => {
            const slider = control.querySelector('input[type="range"]');
            const output = control.querySelector('output');

            function update() {
                slider.value = sizes.indexOf(size);
                output.value = size + '%';
                slider.setAttribute('aria-valuetext', size + '%');
                applySize();
            }

            function changeSize(value) {
                size = value;
                update();
                try { localStorage.setItem(key, String(size)); } catch { /* Optional storage. */ }
            }

            slider.addEventListener('input', () => changeSize(sizes[Number(slider.value)]));
            control.querySelector('.font-size-reset').addEventListener('click', () => changeSize(100));
            update();
        });
    });
})();
