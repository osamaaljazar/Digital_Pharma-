const packageDialog = document.querySelector('.medication-package-dialog');
const enlargedPackage = packageDialog.querySelector('img');

document.querySelectorAll('[data-package-preview]').forEach(button => {
    const image = button.querySelector('img');
    const status = button.parentElement.querySelector('[data-package-status]');
    const update = () => {
        const available = image.naturalWidth > 0;
        button.disabled = !available;
        status.hidden = available;
        if (!available) status.textContent = 'صورة العبوة غير متوفرة';
    };
    image.addEventListener('load', update);
    image.addEventListener('error', update);
    if (image.complete) update();

    button.addEventListener('click', () => {
        if (typeof packageDialog.showModal !== 'function') {
            window.open(image.src, '_blank', 'noopener,noreferrer');
            return;
        }
        enlargedPackage.src = image.currentSrc || image.src;
        enlargedPackage.alt = image.alt;
        packageDialog.showModal();
    });
});
