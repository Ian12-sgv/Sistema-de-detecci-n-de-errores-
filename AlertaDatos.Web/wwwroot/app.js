const state = {
  page: 1,
  pageSize: 50,
  total: 0,
  selectedAlertId: null,
  warehouses: []
};

const els = {
  totalAlerts: document.querySelector("#totalAlerts"),
  pendingAlerts: document.querySelector("#pendingAlerts"),
  reviewedAlerts: document.querySelector("#reviewedAlerts"),
  resolvedAlerts: document.querySelector("#resolvedAlerts"),
  ignoredAlerts: document.querySelector("#ignoredAlerts"),
  lastRun: document.querySelector("#lastRun"),
  lastDetected: document.querySelector("#lastDetected"),
  lastNew: document.querySelector("#lastNew"),
  lastExisting: document.querySelector("#lastExisting"),
  statusFilter: document.querySelector("#statusFilter"),
  searchInput: document.querySelector("#searchInput"),
  alertsBody: document.querySelector("#alertsBody"),
  pageInfo: document.querySelector("#pageInfo"),
  prevPage: document.querySelector("#prevPage"),
  nextPage: document.querySelector("#nextPage"),
  refreshButton: document.querySelector("#refreshButton"),
  scanButton: document.querySelector("#scanButton"),
  drawer: document.querySelector("#detailDrawer"),
  closeDrawer: document.querySelector("#closeDrawer"),
  detailTitle: document.querySelector("#detailTitle"),
  detailCode: document.querySelector("#detailCode"),
  detailReference: document.querySelector("#detailReference"),
  detailStores: document.querySelector("#detailStores"),
  detailWarehouse: document.querySelector("#detailWarehouse"),
  detailRegion: document.querySelector("#detailRegion"),
  detailFirst: document.querySelector("#detailFirst"),
  detailLast: document.querySelector("#detailLast"),
  detailStatus: document.querySelector("#detailStatus"),
  detailNotes: document.querySelector("#detailNotes"),
  saveDetail: document.querySelector("#saveDetail"),
  toast: document.querySelector("#toast")
};

let searchTimer = 0;

init();

function init() {
  els.refreshButton.addEventListener("click", loadAll);
  els.scanButton.addEventListener("click", runScan);
  els.statusFilter.addEventListener("change", () => {
    state.page = 1;
    loadAlerts();
  });
  els.searchInput.addEventListener("input", () => {
    clearTimeout(searchTimer);
    searchTimer = setTimeout(() => {
      state.page = 1;
      loadAlerts();
    }, 260);
  });
  els.prevPage.addEventListener("click", () => {
    if (state.page > 1) {
      state.page -= 1;
      loadAlerts();
    }
  });
  els.nextPage.addEventListener("click", () => {
    if (state.page < totalPages()) {
      state.page += 1;
      loadAlerts();
    }
  });
  els.closeDrawer.addEventListener("click", closeDrawer);
  els.drawer.addEventListener("click", (event) => {
    if (event.target === els.drawer) {
      closeDrawer();
    }
  });
  els.saveDetail.addEventListener("click", saveAlert);

  loadAll();
}

async function loadAll() {
  await loadDashboard();
  await loadAlerts();
}

async function loadDashboard() {
  try {
    const data = await api("/api/dashboard");
    const totals = data.totals ?? {};
    els.totalAlerts.textContent = formatNumber(totals.total);
    els.pendingAlerts.textContent = formatNumber(totals.pendientes);
    els.reviewedAlerts.textContent = formatNumber(totals.revisadas);
    els.resolvedAlerts.textContent = formatNumber(totals.resueltas);
    els.ignoredAlerts.textContent = formatNumber(totals.ignoradas);

    if (data.lastRun) {
      els.lastRun.textContent = `#${data.lastRun.id} · ${formatDate(data.lastRun.finishedAt ?? data.lastRun.startedAt)}`;
      els.lastDetected.textContent = formatNumber(data.lastRun.detectedCount);
      els.lastNew.textContent = formatNumber(data.lastRun.newCount);
      els.lastExisting.textContent = formatNumber(data.lastRun.existingCount);
    } else {
      els.lastRun.textContent = "Sin datos";
      els.lastDetected.textContent = "0";
      els.lastNew.textContent = "0";
      els.lastExisting.textContent = "0";
    }

    state.warehouses = data.warehouses ?? [];
  } catch (error) {
    showToast(error.message);
  }
}

async function loadAlerts() {
  try {
    const params = new URLSearchParams();
    params.set("page", state.page);
    params.set("pageSize", state.pageSize);

    if (els.statusFilter.value) {
      params.set("status", els.statusFilter.value);
    }

    if (els.searchInput.value.trim()) {
      params.set("search", els.searchInput.value.trim());
    }

    const data = await api(`/api/alerts?${params.toString()}`);
    state.total = data.total ?? 0;
    state.page = data.page ?? 1;
    state.pageSize = data.pageSize ?? 50;
    renderAlerts(data.items ?? []);
    renderPager();
  } catch (error) {
    showToast(error.message);
  }
}

async function runScan() {
  if (!confirm("Ejecutar una revision nueva puede tardar unos segundos. ¿Continuar?")) {
    return;
  }

  setBusy(els.scanButton, true, "Ejecutando...");
  try {
    const result = await api("/api/scan", { method: "POST" });
    showToast(`Revision #${result.runId}: ${formatNumber(result.detectedCount)} detectadas, ${formatNumber(result.newCount)} nuevas.`);
    await loadAll();
  } catch (error) {
    showToast(error.message);
  } finally {
    setBusy(els.scanButton, false, "▶ Ejecutar revision");
  }
}

async function openAlert(id) {
  try {
    const alert = await api(`/api/alerts/${id}`);
    state.selectedAlertId = id;
    els.detailTitle.textContent = alert.nombre || "Producto sin nombre";
    els.detailCode.textContent = alert.codigoBarra || "-";
    els.detailReference.textContent = alert.referencia || "-";
    els.detailStores.textContent = alert.tiendas || "-";
    els.detailWarehouse.textContent = alert.bodega || "SIN REGISTRO EN BODEGAS";
    els.detailRegion.textContent = alert.region || "-";
    els.detailFirst.textContent = formatDate(alert.firstDetectedAt);
    els.detailLast.textContent = formatDate(alert.lastDetectedAt);
    els.detailStatus.value = alert.status;
    els.detailNotes.value = alert.notes || "";
    els.drawer.classList.add("open");
    els.drawer.setAttribute("aria-hidden", "false");
  } catch (error) {
    showToast(error.message);
  }
}

async function saveAlert() {
  if (!state.selectedAlertId) {
    return;
  }

  setBusy(els.saveDetail, true, "Guardando...");
  try {
    await api(`/api/alerts/${state.selectedAlertId}`, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        status: els.detailStatus.value,
        notes: els.detailNotes.value
      })
    });
    showToast("Alerta actualizada.");
    closeDrawer();
    await loadAll();
  } catch (error) {
    showToast(error.message);
  } finally {
    setBusy(els.saveDetail, false, "Guardar cambios");
  }
}

function renderAlerts(items) {
  els.alertsBody.innerHTML = "";

  if (!items.length) {
    els.alertsBody.innerHTML = `<tr><td class="empty-row" colspan="7">No hay alertas con esos filtros.</td></tr>`;
    return;
  }

  for (const alert of items) {
    const tr = document.createElement("tr");
    tr.innerHTML = `
      <td>${escapeHtml(alert.codigoBarra || "-")}</td>
      <td class="product">${escapeHtml(alert.nombre || "-")}</td>
      <td>${escapeHtml(alert.referencia || "-")}</td>
      <td class="stores">${escapeHtml(alert.tiendas || "-")}</td>
      <td>${escapeHtml(alert.bodega || "-")}</td>
      <td><span class="badge ${escapeHtml(alert.status)}">${escapeHtml(alert.status)}</span></td>
      <td>${formatDate(alert.firstDetectedAt)}</td>
      <td><button class="link-button" type="button">Ver</button></td>
    `;
    tr.querySelector("button").addEventListener("click", () => openAlert(alert.id));
    els.alertsBody.appendChild(tr);
  }
}

function renderPager() {
  const pages = totalPages();
  const start = state.total === 0 ? 0 : (state.page - 1) * state.pageSize + 1;
  const end = Math.min(state.page * state.pageSize, state.total);

  els.pageInfo.textContent = `${formatNumber(start)}-${formatNumber(end)} de ${formatNumber(state.total)} · Pagina ${state.page} de ${pages}`;
  els.prevPage.disabled = state.page <= 1;
  els.nextPage.disabled = state.page >= pages;
}

function closeDrawer() {
  state.selectedAlertId = null;
  els.drawer.classList.remove("open");
  els.drawer.setAttribute("aria-hidden", "true");
}

function totalPages() {
  return Math.max(Math.ceil(state.total / state.pageSize), 1);
}

async function api(url, options = {}) {
  const response = await fetch(url, options);
  if (!response.ok) {
    let message = `Error ${response.status}`;
    try {
      const body = await response.json();
      message = body.detail || body.title || body.message || message;
    } catch {
      message = await response.text() || message;
    }
    throw new Error(message);
  }

  if (response.status === 204) {
    return null;
  }

  return response.json();
}

function setBusy(button, isBusy, label) {
  button.disabled = isBusy;
  button.textContent = label;
}

function showToast(message) {
  els.toast.textContent = message;
  els.toast.classList.add("show");
  window.setTimeout(() => els.toast.classList.remove("show"), 4200);
}

function formatNumber(value) {
  return new Intl.NumberFormat("es-VE").format(value ?? 0);
}

function formatDate(value) {
  if (!value) {
    return "-";
  }

  return new Intl.DateTimeFormat("es-VE", {
    dateStyle: "short",
    timeStyle: "short"
  }).format(new Date(value));
}

function escapeHtml(value) {
  return String(value ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#039;");
}
