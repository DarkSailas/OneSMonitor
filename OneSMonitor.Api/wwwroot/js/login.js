document.getElementById('loginForm').addEventListener('submit', async (e) => {
    e.preventDefault();

    const usernameEl = document.getElementById('username');
    const passwordEl = document.getElementById('password');
    const loginBtn = document.getElementById('loginBtn');
    const btnText = document.getElementById('btnText');
    const btnSpinner = document.getElementById('btnSpinner');
    const errorMsg = document.getElementById('errorMsg');

    const username = usernameEl.value;
    const password = passwordEl.value;

    // Rate limiting: блокируем кнопку на 2 секунды после каждой попытки
    if (loginBtn.disabled) return;

    // Сброс интерфейса
    errorMsg.style.display = 'none';
    loginBtn.disabled = true;
    btnText.style.display = 'none';
    btnSpinner.style.display = 'inline-block';

    try {
        const response = await fetch('/api/auth/login', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                'X-CSRF-TOKEN': getCookie('XSRF-TOKEN')
            },
            body: JSON.stringify({ username, password })
        });

        if (response.ok) {
            window.location.href = '/index.html';
        } else if (response.status === 401) {
            // Неверные учётные данные
            const data = await response.json().catch(() => ({}));
            errorMsg.textContent = data.error || 'Неверное имя пользователя или пароль.';
            errorMsg.style.display = 'block';
        } else if (response.status === 403) {
            // Доступ запрещён
            errorMsg.textContent = 'Доступ запрещён. У вас нет прав на использование системы.';
            errorMsg.style.display = 'block';
        } else if (response.status === 429) {
            // Слишком много запросов (rate limiting)
            errorMsg.textContent = 'Слишком много попыток входа. Попробуйте позже.';
            errorMsg.style.display = 'block';
        } else {
            // Другие ошибки (500 и т.д.)
            const data = await response.json().catch(() => ({}));
            errorMsg.textContent = data.error || 'Ошибка сервера. Попробуйте позже.';
            errorMsg.style.display = 'block';
        }
    } catch (err) {
        errorMsg.textContent = 'Сервер недоступен. Попробуйте позже.';
        errorMsg.style.display = 'block';
    } finally {
        // Разблокируем кнопку через 2 секунды (rate limiting)
        setTimeout(() => {
            loginBtn.disabled = false;
            btnText.style.display = 'inline';
            btnSpinner.style.display = 'none';
        }, 2000);
    }
});

function getCookie(name) {
    const value = `; ${document.cookie}`;
    const parts = value.split(`; ${name}=`);
    if (parts.length === 2) return parts.pop().split(';').shift();
}
