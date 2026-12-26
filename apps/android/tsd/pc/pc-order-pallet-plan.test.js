"use strict";

const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const settle = () => new Promise(resolve => setImmediate(resolve));
function deferred() {
  let resolve, reject;
  const promise = new Promise((ok, fail) => { resolve = ok; reject = fail; });
  return { promise, resolve, reject };
}

// Exercise the real order modal event handlers, including the generated controls.
class Element {
  constructor() { this.children = {}; this.handlers = {}; this.isConnected = true; this.value = ""; }
  set innerHTML(html) {
    this.html = html;
    this.children = {};
    for (const match of html.matchAll(/<[^>]*\bid="([^"]+)"[^>]*>/g)) {
      const child = new Element();
      child.checked = /\schecked(?=[\s>])/.test(match[0]);
      child.disabled = /\sdisabled(?=[\s>])/.test(match[0]);
      this.children[match[1]] = child;
    }
  }
  get innerHTML() { return this.html || ""; }
  querySelector(selector) {
    if (!selector.startsWith("#")) return null;
    const id = selector.slice(1);
    if (this.children[id]) return this.children[id];
    for (const child of Object.values(this.children)) {
      const result = child.querySelector(selector);
      if (result) return result;
    }
    return null;
  }
  querySelectorAll() { return []; }
  addEventListener(event, handler) { this.handlers[event] = handler; }
}

const baseOrder = { id: 42, order_ref: "SO-42", order_type: "CUSTOMER", order_status: "IN_PROGRESS" };
const lines = [
  { id: 100, item_id: 7, item_name: "A", qty_ordered: 3600, production_pallet_group: "" },
  { id: 101, item_id: 8, item_name: "B", qty_ordered: 800, production_pallet_group: "mixed" },
];
const preview = {
  ok: true, order_id: 42, has_warning: true, safe_line_count: 1, message: "Internal supply",
  warehouse_hu_candidates: [
    { hu_code: "HU-stock", item_id: 7, target_order_line_id: 100, item_name: "A", qty: 100, selected_by_default: true },
    { hu_code: "HU-block", item_id: 7, target_order_line_id: 100, item_name: "A", qty: 200, selected_by_default: true, disabled_reason: "Reserved" },
  ],
  internal_planned_hu_candidates: [
    { production_pallet_id: 501, hu_code: "HU-int", item_name: "A", planned_qty: 600, source_order_ref: "IN-1", status: "PRINTED", selected_by_default: true },
    { production_pallet_id: 502, hu_code: "HU-int2", item_name: "A", planned_qty: 600, source_order_ref: "IN-2", status: "PLANNED", selected_by_default: false },
  ],
  adoptable_internal_planned_hus: [{ production_pallet_id: 501, hu_code: "HU-int", item_name: "A", planned_qty: 600, source_order_ref: "IN-1", will_require_reprint: true }],
};
const planResult = mode => {
  const selected = mode === "apply_selected_coverage_then_plan";
  return { order_id: 42, mode, production_required: true, message: "OK", newly_planned_pallet_count: selected ? 1 : 0, planned_pallet_count: 3,
    remaining_qty: 1200, adopted_pallet_count: selected ? 1 : 0, adopted_qty: selected ? 600 : 0, bound_warehouse_hu_count: selected ? 1 : 0, bound_warehouse_qty: selected ? 100 : 0, skipped_lines: [] };
};
const deletePreview = { order_id: 42, rows: [
  { pallet_id: 501, hu_code: "HU-int", item_name: "A", planned_qty: 600, is_selectable: true, is_selected_by_default: true, return_plan_warning: "IN-1 will reopen" },
  { pallet_id: 502, hu_code: "HU-own", item_name: "A", planned_qty: 600, is_selectable: true, is_selected_by_default: true },
  { pallet_id: 503, hu_code: "HU-filled", item_name: "A", planned_qty: 600, is_selectable: false, is_selected_by_default: true, disabled_reason: "FILLED" },
] };

function fixture(order = baseOrder, initialCapability = true) {
  let capability = initialCapability, confirmValue = true, confirmations = [], calls = [], modal, orderRead = null,
    previewRead = Promise.resolve(preview), removeRead = Promise.resolve(deletePreview), write = null, reloads = 0, invalidations = 0;
  const source = { ...order };
  const document = { body: { appendChild(el) { modal = el; el.parentNode = this; }, removeChild(el) { el.isConnected = false; el.parentNode = null; } }, createElement: () => new Element() };
  const context = { window: { confirm(message) { confirmations.push(message); return confirmValue; } }, document };
  vm.createContext(context);
  vm.runInContext(fs.readFileSync(path.join(__dirname, "pc-order-modal.js"), "utf8"), context);
  const api = context.window.FlowStockPcOrderModal;
  api.init({
    fetchJson(url, options) {
      calls.push({ url, options });
      if (options && options.method === "POST") {
        const request = JSON.parse(options.body);
        return write || Promise.resolve(url.endsWith("/plan") ? planResult(request.mode) : {
          success: true, message: "Removed", removed_pallet_count: 1, removed_line_count: 1, removed_pallet_ids: request.pallet_ids, skipped_pallet_ids: [],
        });
      }
      if (url.endsWith("/pre-plan-coverage-preview")) return previewRead;
      if (url.endsWith("/cancel-plan-options")) return removeRead;
      if (url.endsWith("/lines")) return Promise.resolve(lines);
      return orderRead || Promise.resolve({ ...source });
    },
    hasCapability: name => capability && name === "ManagePalletPlan", escapeHtml: String, formatDate: String, formatQuantity: String,
    isInternalOrder: order => order.order_type === "INTERNAL", isShippedOrder: () => false, getShipmentReadiness: () => null,
    renderReadinessBadge: () => "", applyOrderReadinessFromLines: () => {}, translatePalletStatus: String,
    getOrderLineHighlightState: () => ({}), renderLinePalletFillingBadge: () => "", getOrderTypeLabel: String,
    bindModalDismiss: () => () => {}, refreshSession: () => { capability = false; return Promise.resolve(); }, onSessionInvalid: () => { invalidations++; },
  });
  return {
    api, source, calls, confirmations,
    open() { api.openOrderModal({ ...source }, () => { reloads++; }); },
    el(id) { return modal.querySelector("#" + id); },
    click(id) { const el = this.el(id); assert.ok(el, id); if (!el.disabled) el.handlers.click(); },
    posts() { return calls.filter(c => c.options?.method === "POST"); },
    body() { return JSON.parse(this.posts().at(-1).options.body); },
    setPreview(value) { previewRead = value; }, setRemove(value) { removeRead = value; }, setWrite(value) { write = value; },
    setOrderRead(value) { orderRead = value; }, setCapability(value) { capability = value; }, setConfirm(value) { confirmValue = value; },
    get reloads() { return reloads; }, get invalidations() { return invalidations; },
  };
}

async function openPlan(f) { f.open(); await settle(); f.click("orderPalletPlanBtn"); f.click("palletCapacityContinue"); await settle(); }

async function run() {
  const forbidden = fixture(baseOrder, false); forbidden.open(); await settle();
  assert.equal(forbidden.el("orderPalletPlanBtn"), null);
  assert.equal(forbidden.calls.length, 2, "no pallet API read or mutation without dedicated capability");

  const pending = fixture({ ...baseOrder, is_pending_confirmation: true }); pending.open(); await settle();
  assert.equal(pending.el("orderPalletPlanBtn"), null);
  for (const status of ["CANCELLED", "MERGED", "SHIPPED", "UNKNOWN"]) {
    const f = fixture({ ...baseOrder, order_status: status }); f.open(); await settle();
    assert.equal(f.el("orderPalletPlanBtn").disabled, true);
    assert.equal(f.el("orderPalletRemoveBtn").disabled, true);
  }
  const shippedInternal = fixture({ ...baseOrder, order_type: "INTERNAL", order_status: "SHIPPED" }); shippedInternal.open(); await settle();
  assert.equal(shippedInternal.el("orderPalletPlanBtn").disabled, true);
  assert.equal(shippedInternal.el("orderPalletRemoveBtn").disabled, false);

  const f = fixture(); f.open(); await settle(); f.click("orderPalletPlanBtn");
  assert.equal(f.el("palletCapacity-101"), null, "mixed HU uses server-owned capacity");
  f.el("palletCapacity-100").value = "0"; f.click("palletCapacityContinue");
  assert.equal(f.posts().length, 0); assert.match(f.el("orderPalletPlanStatus").textContent, /положительный/);
  f.el("palletCapacity-100").value = "2250,5"; f.click("palletCapacityContinue"); await settle();
  assert.equal(f.el("palletChoice-warehouse-0").checked, true);
  assert.match(f.el("orderPalletPlanStatus").textContent, /HU-int: A, 600, заказ IN-1.*перепечатка в WPF/);
  assert.match(f.el("palletCoverageSelectionSummary").textContent, /складских HU: 1; из INTERNAL: 1/);
  assert.equal(f.el("palletChoice-warehouse-1").disabled, true);
  assert.equal(f.el("palletChoice-warehouse-1").checked, false);
  f.el("palletChoice-warehouse-1").checked = true; // tampered disabled selection is still excluded
  f.el("palletChoice-internal-0").checked = false;
  f.el("palletChoice-internal-0").handlers.change();
  assert.match(f.el("palletCoverageSelectionSummary").textContent, /из INTERNAL: 0/);
  f.el("palletChoice-internal-1").checked = true;
  f.el("palletChoice-internal-1").handlers.change();
  const write = deferred(); f.setWrite(write.promise);
  const oldHandler = f.el("palletApplySelected").handlers.click;
  f.click("palletApplySelected"); oldHandler();
  assert.equal(f.posts().length, 1, "double submit cannot start another write");
  assert.equal(f.el("modalCloseBtn").disabled, true, "modal stays open while a plan mutation is in flight");
  f.api.getOpenOrderModalController().close();
  assert.ok(f.api.hasOpenOrderModal(), "backdrop/Escape cannot close an in-flight write");
  assert.deepEqual(f.body(), { mode: "apply_selected_coverage_then_plan", capacity_overrides: [{ order_line_id: 100, max_qty_per_hu_override: 2250.5 }],
    selected_warehouse_hus: [{ hu_code: "HU-stock", item_id: 7, target_order_line_id: 100 }], selected_internal_production_pallet_ids: [502], plan_remainder: true });
  assert.equal(f.posts()[0].options.timeoutMs, 120000);
  write.resolve(planResult("apply_selected_coverage_then_plan")); await settle();
  assert.equal(f.reloads, 1); assert.match(f.el("orderPalletPlanStatus").textContent, /Перенесено из INTERNAL/);
  assert.match(f.el("orderPalletPlanStatus").textContent, /Новых паллет: 1; всего в плане: 3/);
  assert.equal(f.el("orderPalletPlanBtn").disabled, false);
  assert.equal(f.el("modalCloseBtn").disabled, false);
  assert.ok(f.calls.every(c => !c.url.includes("print")), "no physical print API in Web flow");

  const cancel = fixture(); await openPlan(cancel); cancel.click("palletActionCancel"); assert.equal(cancel.posts().length, 0);
  const safe = fixture(); await openPlan(safe); safe.click("palletPlanSafe"); await settle(); assert.equal(safe.body().mode, "skip_internal_supply");
  const noSafe = fixture(); noSafe.setPreview(Promise.resolve({ ...preview, safe_line_count: 0 })); await openPlan(noSafe);
  assert.equal(noSafe.el("palletPlanSafe").disabled, true); assert.equal(noSafe.posts().length, 0);
  const full = fixture(); await openPlan(full); full.click("palletPlanFull"); await settle(); assert.deepEqual(full.body(), { mode: "full", capacity_overrides: [] });
  const empty = fixture(); empty.setPreview(Promise.resolve({ ...preview, has_warning: false, warehouse_hu_candidates: [], internal_planned_hu_candidates: [] })); await openPlan(empty);
  assert.equal(empty.body().mode, "full");
  const internal = fixture({ ...baseOrder, order_type: "INTERNAL" }); await openPlan(internal);
  assert.equal(internal.body().mode, "full"); assert.ok(internal.calls.every(c => !c.url.includes("pre-plan-coverage")));
  for (const ordinary of [safe, full, empty, internal]) {
    const status = ordinary.el("orderPalletPlanStatus").textContent;
    assert.match(status, /Всего в плане: 3; осталось наполнить: 1200/);
    assert.doesNotMatch(status, /Новых паллет:/, "ordinary modes do not expose a server per-call new pallet count");
  }

  const bad = fixture(); bad.setPreview(Promise.resolve({ ok: true, order_id: 999 })); await openPlan(bad);
  assert.equal(bad.posts().length, 0); assert.match(bad.el("orderPalletPlanStatus").textContent, /Некорректный/);
  const offline = fixture(); const failedPreview = deferred(); offline.setPreview(failedPreview.promise);
  offline.open(); await settle(); offline.click("orderPalletPlanBtn"); offline.click("palletCapacityContinue"); failedPreview.reject(new Error("offline")); await settle();
  assert.equal(offline.posts().length, 0); assert.ok(offline.el("palletPlanWithoutPreview")); offline.click("palletActionCancel"); assert.equal(offline.posts().length, 0);
  const noAuth = fixture(); const unauthorizedPreview = deferred(); noAuth.setPreview(unauthorizedPreview.promise);
  noAuth.open(); await settle(); noAuth.click("orderPalletPlanBtn"); noAuth.click("palletCapacityContinue"); unauthorizedPreview.reject(Object.assign(new Error("Forbidden"), { status: 403 })); await settle();
  assert.equal(noAuth.posts().length, 0); assert.equal(noAuth.el("orderPalletPlanBtn"), null);

  const stale = fixture(); await openPlan(stale); const failWrite = deferred(); stale.setWrite(failWrite.promise);
  stale.click("palletApplySelected"); failWrite.reject(Object.assign(new Error("stale candidate"), { status: 409 })); await settle();
  assert.equal(stale.posts().length, 1); assert.match(stale.el("orderPalletPlanStatus").textContent, /автоматически запрос не повторяется/);

  assert.equal(stale.el("modalCloseBtn").disabled, false);

  const invalidDuringWrite = fixture(); await openPlan(invalidDuringWrite);
  const deniedWrite = deferred(); invalidDuringWrite.setWrite(deniedWrite.promise);
  invalidDuringWrite.click("palletPlanFull"); deniedWrite.reject(Object.assign(new Error("Expired"), { status: 401 })); await settle();
  assert.equal(invalidDuringWrite.posts().length, 1);
  assert.equal(invalidDuringWrite.invalidations, 1);
  assert.equal(invalidDuringWrite.api.hasOpenOrderModal(), false, "session loss forcibly closes the busy modal");

  const deletion = fixture(); deletion.open(); await settle(); deletion.click("orderPalletRemoveBtn"); await settle();
  assert.equal(deletion.el("palletChoice-remove-2").disabled, true);
  deletion.click("palletRemoveClear"); deletion.click("palletRemoveConfirm"); assert.equal(deletion.posts().length, 0);
  deletion.el("palletChoice-remove-0").checked = true; deletion.el("palletChoice-remove-2").checked = true;
  deletion.setConfirm(false); deletion.click("palletRemoveConfirm"); assert.equal(deletion.posts().length, 0);
  assert.match(deletion.confirmations[0], /IN-1 will reopen/);
  deletion.setConfirm(true); deletion.click("palletRemoveConfirm"); await settle();
  assert.deepEqual(deletion.body(), { pallet_ids: [501] }); assert.match(deletion.posts()[0].url, /\/cancel-plan$/);
  assert.equal(deletion.reloads, 1);

  const closed = fixture(); const latePreview = deferred(); closed.setPreview(latePreview.promise);
  closed.open(); await settle(); closed.click("orderPalletPlanBtn"); closed.click("palletCapacityContinue"); closed.api.getOpenOrderModalController().close();
  latePreview.resolve({ ...preview, has_warning: false, warehouse_hu_candidates: [], internal_planned_hu_candidates: [] }); await settle();
  assert.equal(closed.posts().length, 0, "closed modal cannot submit a late preview");

  const revoked = fixture(); const revokedPreview = deferred(); revoked.setPreview(revokedPreview.promise);
  revoked.open(); await settle(); revoked.click("orderPalletPlanBtn"); revoked.click("palletCapacityContinue"); revoked.setCapability(false);
  revokedPreview.resolve({ ...preview, has_warning: false, warehouse_hu_candidates: [], internal_planned_hu_candidates: [] }); await settle();
  assert.equal(revoked.posts().length, 0); assert.equal(revoked.el("orderPalletPlanBtn"), null);
  assert.equal(revoked.api.getOpenOrderModalController().palletActive, false);

  const race = fixture(); race.open(); await settle(); const oldRead = deferred(); race.setOrderRead(oldRead.promise);
  const poll = race.api.getOpenOrderModalController().refresh(); race.click("orderPalletPlanBtn"); race.click("palletCapacityContinue"); await settle();
  race.click("palletPlanFull"); await settle(); assert.equal(race.el("orderPalletPlanBtn").disabled, true);
  race.source.order_status = "ACCEPTED"; race.setOrderRead(null); oldRead.resolve({ ...baseOrder, order_status: "DRAFT" }); await poll; await settle();
  assert.equal(race.api.getOpenOrderModalController().order.order_status, "ACCEPTED", "post-mutation canonical reload wins over late poll");
  assert.equal(race.el("orderPalletPlanBtn").disabled, false);
  console.log("PC order pallet planning and selected cancellation tests passed.");
}

run().catch(error => { console.error(error); process.exitCode = 1; });
