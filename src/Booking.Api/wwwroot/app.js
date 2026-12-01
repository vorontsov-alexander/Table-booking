const byId = id => document.getElementById(id);
const form = byId('filters');
const dateField = byId('date');
const timeField = byId('time');
const durationField = byId('duration');
const guestsField = byId('guests');
const plan = byId('plan');
const tableGroup = byId('tables');
const searchButton = byId('search');
const confirmButton = byId('confirm');
const roomMessage = byId('booking-message');
const historyMessage = byId('history-message');
const cancelDialog = byId('cancel-dialog');
const storageKey = 'quiet-garden-reservation-ids';
const pendingKey = 'quiet-garden-pending-reservation';
const zone = 'Europe/Moscow';
const dateFormat = new Intl.DateTimeFormat('ru-RU', { timeZone: zone, day: 'numeric', month: 'long' });
const timeFormat = new Intl.DateTimeFormat('ru-RU', { timeZone: zone, hour: '2-digit', minute: '2-digit' });
const fullDate = new Intl.DateTimeFormat('ru-RU', { timeZone: zone, year: 'numeric', month: 'long', day: 'numeric' });
const plural = new Intl.PluralRules('ru');
const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;

let ids = readStorage(storageKey, []);
if (!Array.isArray(ids)) ids = [];
ids = ids.filter(id => typeof id === 'string' && uuid.test(id));
let pending = readStorage(pendingKey, null);
let catalog = [];
let catalogRequest;
let available = new Set();
let selected = null;
let slot = null;
let availabilityRequest;
let bookingBusy = false;
let historyRun = 0;
let cancelTarget;
let historyNotice = '';

function readStorage(key, fallback) {
  try {
    return JSON.parse(localStorage.getItem(key)) ?? fallback;
  } catch {
    return fallback;
  }
}

function writeStorage(key, value) {
  try {
    localStorage.setItem(key, JSON.stringify(value));
  } catch {
  }
}

function setMessage(element, message, error = false) {
  element.textContent = message;
  element.dataset.error = String(error);
}

async function request(path, options) {
  const response = await fetch(path, options);
  if (!response.ok) {
    const error = new Error('Request failed');
    error.status = response.status;
    throw error;
  }
  return response.json();
}

function dateKey(value) {
  const parts = new Intl.DateTimeFormat('ru-RU', {
    timeZone: zone, year: 'numeric', month: '2-digit', day: '2-digit'
  }).formatToParts(value);
  return ['year', 'month', 'day'].map(type => parts.find(part => part.type === type).value).join('-');
}

function guestLabel(count) {
  return `${count} ${plural.select(count) === 'one' ? 'гость' : plural.select(count) === 'few' ? 'гостя' : 'гостей'}`;
}

function describeSlot(startsAt, endsAt, formatter = dateFormat) {
  const start = new Date(startsAt);
  const end = new Date(endsAt);
  const endingDay = dateKey(start) === dateKey(end) ? '' : `${dateFormat.format(end)}, `;
  return `${formatter.format(start)}, ${timeFormat.format(start)}–${endingDay}${timeFormat.format(end)}`;
}

function updateCounter() {
  const count = guestsField.valueAsNumber;
  byId('fewer').disabled = bookingBusy || count <= 1;
  byId('more').disabled = bookingBusy || count >= 6;
}

function renderTables(focusNumber) {
  const fragment = document.createDocumentFragment();
  for (const table of catalog) {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'table';
    button.dataset.capacity = table.capacity;
    button.dataset.number = table.number;
    button.disabled = bookingBusy || !slot || !available.has(table.id);
    button.setAttribute('aria-pressed', String(selected?.id === table.id));
    const status = !slot ? 'доступность не проверена' : !available.has(table.id) ? 'недоступен' : 'свободен';
    button.setAttribute('aria-label', `Стол ${table.number}, мест: ${table.capacity}, ${status}`);

    const icon = document.createElement('span');
    icon.className = 'table-icon';
    icon.setAttribute('aria-hidden', 'true');
    for (let seat = 0; seat < Math.min(table.capacity, 6); seat++) {
      const chair = document.createElement('span');
      chair.className = 'chair';
      icon.append(chair);
    }
    const top = document.createElement('span');
    top.className = 'table-top';
    top.textContent = table.number;
    icon.append(top);

    const capacity = document.createElement('span');
    capacity.textContent = `${table.capacity} ${table.capacity < 5 ? 'места' : 'мест'}`;
    button.append(icon, capacity);
    button.addEventListener('click', () => {
      selected = selected?.id === table.id ? null : table;
      renderTables(table.number);
      renderSelection();
      if (selected) {
        setMessage(roomMessage, `Выбран стол ${selected.number}. Подтвердите бронь, чтобы закрепить его за вами.`);
        if (matchMedia('(max-width: 640px)').matches) {
          byId('selection').scrollIntoView({ block: 'nearest' });
        }
      } else {
        setMessage(roomMessage, 'Выберите свободный стол на схеме.');
      }
    });
    fragment.append(button);
  }
  tableGroup.replaceChildren(fragment);
  if (focusNumber) tableGroup.querySelector(`[data-number="${focusNumber}"]`)?.focus({ preventScroll: true });
}

function renderSelection() {
  byId('selection').hidden = !selected;
  byId('selection-title').textContent = selected && slot
    ? `Стол ${selected.number} · ${guestLabel(slot.guests)}`
    : '';
  confirmButton.disabled = bookingBusy || !selected;
  confirmButton.textContent = bookingBusy ? 'Подтверждаем…' : 'Подтвердить бронь';
}

function clearAvailability() {
  availabilityRequest?.abort();
  availabilityRequest = null;
  plan.setAttribute('aria-busy', 'false');
  searchButton.textContent = 'Найти свободные столы';
  slot = null;
  selected = null;
  available = new Set();
  byId('slot-label').textContent = 'Доступность зависит от времени и числа гостей';
  renderTables();
  renderSelection();
}

async function ensureCatalog() {
  if (catalog.length) return;
  catalogRequest ??= request('/tables');
  try {
    catalog = await catalogRequest;
  } finally {
    catalogRequest = null;
  }
}

async function findTables() {
  clearAvailability();
  if (!form.reportValidity()) return;

  const start = new Date(`${dateField.value}T${timeField.value}:00+03:00`);
  if (Number.isNaN(start.getTime()) || start <= new Date()) {
    setMessage(roomMessage, 'Выберите время в будущем.', true);
    return;
  }

  const query = {
    startsAt: start.toISOString(),
    endsAt: new Date(start.getTime() + Number(durationField.value) * 60000).toISOString(),
    guests: guestsField.valueAsNumber
  };
  const controller = new AbortController();
  availabilityRequest = controller;
  searchButton.textContent = 'Ищем столы…';
  plan.setAttribute('aria-busy', 'true');
  setMessage(roomMessage, 'Проверяем доступность столов…');
  try {
    const [, matches] = await Promise.all([
      ensureCatalog(),
      request(`/tables/availability?${new URLSearchParams(query)}`, { signal: controller.signal })
    ]);
    if (availabilityRequest !== controller) return;
    slot = query;
    available = new Set(matches.map(table => table.id));
    byId('slot-label').textContent = `${describeSlot(query.startsAt, query.endsAt)} · ${guestLabel(query.guests)}`;
    renderTables();
    setMessage(roomMessage, available.size
      ? 'Выберите свободный стол на схеме.'
      : 'Свободных столов нет. Попробуйте другое время или измените число гостей.');
  } catch {
    if (availabilityRequest === controller) {
      renderTables();
      setMessage(roomMessage, 'Не удалось проверить столы. Попробуйте поиск ещё раз.', true);
    }
  } finally {
    if (availabilityRequest === controller) {
      availabilityRequest = null;
      searchButton.textContent = 'Найти свободные столы';
      plan.setAttribute('aria-busy', 'false');
    }
  }
}

function updateCount() {
  const counter = byId('reservation-count');
  counter.hidden = !ids.length;
  counter.textContent = ids.length;
}

function remember(id) {
  ids = [id, ...ids.filter(previous => previous !== id)];
  writeStorage(storageKey, ids);
  updateCount();
}

function setBookingBusy(value) {
  bookingBusy = value;
  for (const field of [dateField, timeField, durationField, guestsField, searchButton]) field.disabled = value;
  updateCounter();
  renderTables();
  renderSelection();
}

async function confirmBooking() {
  if (!selected || !slot || bookingBusy) return;
  const body = JSON.stringify({ tableId: selected.id, ...slot });
  if (pending?.body !== body || !uuid.test(pending.id)) {
    pending = { id: crypto.randomUUID(), body };
    writeStorage(pendingKey, pending);
  }

  setBookingBusy(true);
  try {
    const reservation = await request(`/reservations/${pending.id}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body
    });
    pending = null;
    writeStorage(pendingKey, null);
    remember(reservation.id);
    clearAvailability();
    historyNotice = 'Бронь подтверждена. Сохраните её код, чтобы найти бронь с другого устройства.';
    openSection('reservations');
  } catch (error) {
    if (error.status === 409) {
      pending = null;
      writeStorage(pendingKey, null);
      await findTablesAfterConflict();
    } else {
      setMessage(roomMessage, 'Подтверждение не получено. Нажмите «Подтвердить бронь» ещё раз, чтобы проверить результат.', true);
    }
  } finally {
    setBookingBusy(false);
    if (selected) confirmButton.focus();
  }
}

async function findTablesAfterConflict() {
  setBookingBusy(false);
  await findTables();
  if (slot) setMessage(roomMessage, 'Этот стол уже заняли. Выберите другой свободный стол или измените время.', true);
}

function showSection() {
  const section = location.hash === '#reservations' ? 'reservations' : 'booking';
  byId('booking').hidden = section !== 'booking';
  byId('reservations').hidden = section !== 'reservations';
  document.querySelector('.hero').hidden = section === 'reservations';
  for (const link of document.querySelectorAll('[data-section]')) {
    if (link.dataset.section === section) link.setAttribute('aria-current', 'location');
    else link.removeAttribute('aria-current');
  }
  if (section === 'reservations') refreshHistory();
  else if (!slot && !availabilityRequest && !bookingBusy) findTables();
}

function openSection(section) {
  if (location.hash !== `#${section}`) history.pushState(null, '', `#${section}`);
  showSection();
  requestAnimationFrame(() => byId(`${section}-title`).focus({ preventScroll: false }));
}

function actionButton(text, handler, style = 'outline') {
  const button = document.createElement('button');
  button.className = `button ${style}`;
  button.type = 'button';
  button.textContent = text;
  button.addEventListener('click', () => handler(button));
  return button;
}

function reservationRow(reservation) {
  const row = document.createElement('article');
  row.className = 'reservation';
  const details = document.createElement('div');
  const title = document.createElement('h3');
  const table = catalog.find(entry => entry.id === reservation.tableId);
  title.textContent = table ? `Стол ${table.number}` : 'Бронь';
  const badge = document.createElement('span');
  const past = new Date(reservation.endsAt) <= new Date();
  const inactive = reservation.cancelledAt || past;
  badge.className = inactive ? 'badge inactive' : 'badge';
  badge.textContent = reservation.cancelledAt ? 'Отменена' : past ? 'Завершена' : 'Подтверждена';
  title.append(badge);
  const slotLine = document.createElement('p');
  slotLine.textContent = `${describeSlot(reservation.startsAt, reservation.endsAt, fullDate)} · ${guestLabel(reservation.guests)}`;
  const code = document.createElement('p');
  code.className = 'code';
  code.textContent = `Код: ${reservation.id}`;
  details.append(title, slotLine, code);

  const actions = document.createElement('div');
  actions.className = 'reservation-actions';
  actions.append(actionButton('Копировать код', async button => {
    try {
      await navigator.clipboard.writeText(reservation.id);
      button.textContent = 'Код скопирован';
    } catch {
      setMessage(historyMessage, 'Не удалось скопировать. Выделите код в карточке брони.', true);
    }
  }));
  if (!inactive) actions.append(actionButton('Отменить', () => {
    cancelTarget = reservation;
    byId('cancel-detail').textContent = slotLine.textContent + '. Стол снова станет доступен.';
    cancelDialog.returnValue = '';
    cancelDialog.showModal();
  }));
  row.append(details, actions);
  return row;
}

async function refreshHistory() {
  const run = ++historyRun;
  const list = byId('reservation-list');
  const refresh = byId('refresh');
  if (!ids.length) {
    setMessage(historyMessage, 'Здесь появятся ваши брони.');
    list.replaceChildren();
    refresh.disabled = false;
    return;
  }
  refresh.disabled = true;
  setMessage(historyMessage, 'Загружаем брони…');

  const results = await Promise.all([
    ensureCatalog().catch(() => {}),
    Promise.allSettled(ids.map(id => request(`/reservations/${id}`)))
  ]);
  if (run !== historyRun) return;
  const rows = results[1].filter(item => item.status === 'fulfilled').map(item => reservationRow(item.value));
  const failures = results[1].some(item => item.status === 'rejected');
  list.replaceChildren(...rows);
  setMessage(historyMessage, failures ? 'Часть броней недоступна. Попробуйте обновить список.' : historyNotice, failures);
  historyNotice = '';
  refresh.disabled = false;
}

form.addEventListener('submit', event => {
  event.preventDefault();
  findTables();
});
form.addEventListener('input', () => {
  clearAvailability();
  updateCounter();
  setMessage(roomMessage, 'Найдите свободные столы с новыми параметрами.');
});
for (const [id, delta] of [['fewer', -1], ['more', 1]]) {
  byId(id).addEventListener('click', () => {
    guestsField.value = Math.max(1, Math.min(6, (guestsField.valueAsNumber || 1) + delta));
    guestsField.dispatchEvent(new Event('input', { bubbles: true }));
  });
}
confirmButton.addEventListener('click', confirmBooking);
byId('refresh').addEventListener('click', refreshHistory);
byId('lookup').addEventListener('submit', async event => {
  event.preventDefault();
  const code = byId('code');
  const id = code.value.trim().toLowerCase();
  if (!uuid.test(id)) {
    setMessage(historyMessage, 'Введите полный код брони.', true);
    code.focus();
    return;
  }
  const button = event.submitter;
  if (button) button.disabled = true;
  try {
    await request(`/reservations/${id}`);
    remember(id);
    code.value = '';
    historyNotice = 'Бронь добавлена в список.';
    await refreshHistory();
  } catch (error) {
    setMessage(historyMessage, error.status === 404 ? 'Бронь с таким кодом не найдена.' : 'Не удалось найти бронь. Попробуйте ещё раз.', true);
  } finally {
    if (button) button.disabled = false;
  }
});
cancelDialog.addEventListener('close', async () => {
  const reservation = cancelTarget;
  cancelTarget = null;
  if (cancelDialog.returnValue !== 'cancel' || !reservation) return;
  try {
    await request(`/reservations/${reservation.id}/cancel`, { method: 'POST' });
    clearAvailability();
    historyNotice = 'Бронь отменена.';
    await refreshHistory();
  } catch {
    setMessage(historyMessage, 'Не удалось отменить бронь. Попробуйте ещё раз.', true);
  }
});
for (const link of document.querySelectorAll('[data-section]')) {
  link.addEventListener('click', event => {
    if (event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    openSection(link.dataset.section);
  });
}
window.addEventListener('hashchange', showSection);

dateField.min = dateKey(new Date());
dateField.value = dateKey(new Date(Date.now() + 86400000));
timeField.value = '19:00';
updateCounter();
updateCount();
showSection();
if (typeof pending?.id === 'string' && uuid.test(pending.id)) {
  const pendingId = pending.id;
  request(`/reservations/${pendingId}`).then(reservation => {
    remember(reservation.id);
    if (pending?.id === pendingId && !bookingBusy) {
      pending = null;
      writeStorage(pendingKey, null);
    }
    if (location.hash === '#reservations') refreshHistory();
  }).catch(() => {});
}
