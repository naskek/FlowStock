(function () {
  "use strict";

  var deps = {};
  var openOrderModalController = null;
  var fetchJson;
  var escapeHtml;
  var formatDate;
  var formatQuantity;
  var isInternalOrder;
  var isShippedOrder;
  var getShipmentReadiness;
  var renderReadinessBadge;
  var applyOrderReadinessFromLines;
  var translatePalletStatus;
  var getOrderLineHighlightState;
  var renderLinePalletFillingBadge;
  var getOrderTypeLabel;
  var bindModalDismiss;

  function init(shared) {
    deps = shared || {};
    fetchJson = deps.fetchJson;
    escapeHtml = deps.escapeHtml;
    formatDate = deps.formatDate;
    formatQuantity = deps.formatQuantity;
    isInternalOrder = deps.isInternalOrder;
    isShippedOrder = deps.isShippedOrder;
    getShipmentReadiness = deps.getShipmentReadiness;
    renderReadinessBadge = deps.renderReadinessBadge;
    applyOrderReadinessFromLines = deps.applyOrderReadinessFromLines;
    translatePalletStatus = deps.translatePalletStatus;
    getOrderLineHighlightState = deps.getOrderLineHighlightState;
    renderLinePalletFillingBadge = deps.renderLinePalletFillingBadge;
    getOrderTypeLabel = deps.getOrderTypeLabel;
    bindModalDismiss = deps.bindModalDismiss;
  }

  function clearOpenOrderModalController() {
    openOrderModalController = null;
  }

  function refreshOpenOrderModalIfNeeded() {
    var controller = openOrderModalController;
    if (!controller || typeof controller.refresh !== "function") {
      return;
    }
    if (controller.modal && !controller.modal.isConnected) {
      clearOpenOrderModalController();
      return;
    }
    controller.refresh();
  }

  function hasOpenOrderModal() {
    return !!openOrderModalController;
  }

  function getOpenOrderModalController() {
    return openOrderModalController;
  }

  function setOpenOrderModalControllerForTest(controller) {
    openOrderModalController = controller || null;
  }
  function getOrderModalContentUpdates(order, lines, expandedOrderLineIds) {
    var isPending = order && order.is_pending_confirmation;
    var isInternal = isInternalOrder(order);
    var showAvailableColumn = !isShippedOrder(order);
    var sourceLines = Array.isArray(lines) ? lines : [];
    var readiness = !isPending && !isInternal && showAvailableColumn ? getShipmentReadiness(sourceLines) : null;

    return {
      datesText:
        "План: " +
        formatDate(order.due_date) +
        " · Факт: " +
        formatDate(order.shipped_at),
      readinessBadgeHtml: renderReadinessBadge(readiness),
      linesHtml: sourceLines.length
        ? renderOrderLinesTable(sourceLines, order, expandedOrderLineIds)
        : "<div>Строк нет.</div>",
    };
  }

  function applyOrderModalContentUpdates(modal, updates) {
    if (!modal || !updates) {
      return;
    }

    var datesEl = modal.querySelector("#orderDatesStatus");
    if (datesEl) {
      datesEl.textContent = updates.datesText;
    }

    var readinessBadge = modal.querySelector("#orderReadinessBadge");
    if (readinessBadge) {
      readinessBadge.outerHTML = updates.readinessBadgeHtml || '<span id="orderReadinessBadge"></span>';
    }

    var wrap = modal.querySelector("#orderLinesWrap");
    if (wrap) {
      wrap.innerHTML = updates.linesHtml;
    }
  }

  function loadOrderModalData(order) {
    var isPending = order && order.is_pending_confirmation;
    if (isPending) {
      return Promise.resolve({
        order: order,
        lines: Array.isArray(order.lines) ? order.lines : [],
      });
    }

    return Promise.all([
      fetchJson("/api/orders/" + encodeURIComponent(order.id)),
      fetchJson("/api/orders/" + encodeURIComponent(order.id) + "/lines"),
    ]).then(function (results) {
      var freshOrder = results[0] || order;
      var lines = Array.isArray(results[1]) ? results[1] : [];
      applyOrderReadinessFromLines(freshOrder, lines);
      return {
        order: freshOrder,
        lines: lines,
        canonical: !!results[0] && Number(results[0].id) === Number(order.id) && Array.isArray(results[1]),
      };
    });
  }

  function populateOrderModalContent(modal, order, lines) {
    var controller =
      openOrderModalController && openOrderModalController.modal === modal
        ? openOrderModalController
        : null;
    var expandedOrderLineIds = controller ? controller.expandedOrderLineIds : {};
    if (controller) {
      controller.lines = Array.isArray(lines) ? lines : [];
    }
    applyOrderModalContentUpdates(modal, getOrderModalContentUpdates(order, lines, expandedOrderLineIds));
    bindOrderLineExpansion(modal, order, lines, expandedOrderLineIds);
    renderPartialOutboundPermission(modal, order);
    renderPalletPlanControls(modal, order);
  }

  function createOrderModalRefreshHandler(modal, order) {
    var refreshInFlight = null;

    return function refreshOrderModalContent(force) {
      if (!modal || !modal.isConnected) {
        if (openOrderModalController && openOrderModalController.modal === modal) clearOpenOrderModalController();
        return Promise.resolve();
      }
      if (refreshInFlight) {
        return force ? refreshInFlight.then(function () { return refreshOrderModalContent(true); }) : Promise.resolve();
      }
      var controller = openOrderModalController;
      if (!controller || controller.modal !== modal || controller.permissionBusy || controller.palletActive) return Promise.resolve();
      var generation = controller ? controller.permissionGeneration : 0;

      refreshInFlight = loadOrderModalData(order)
        .then(function (payload) {
          if (!modal.isConnected) {
            if (openOrderModalController === controller) clearOpenOrderModalController();
            return;
          }
          if (controller !== openOrderModalController || generation !== controller.permissionGeneration) return;

          var freshOrder = payload && payload.order ? payload.order : order;
          if (freshOrder && freshOrder !== order) {
            Object.keys(freshOrder).forEach(function (key) {
              order[key] = freshOrder[key];
            });
          }
          if (controller) {
            controller.permissionLoaded = true;
            controller.permissionMessage = "";
            controller.palletLoaded = payload.canonical === true;
          }

          populateOrderModalContent(modal, order, payload.lines);
        })
        .catch(function () {
          if (!modal || modal.isConnected === false) {
            return;
          }
          if (controller !== openOrderModalController || generation !== controller.permissionGeneration) return;
          var wrap = modal.querySelector("#orderLinesWrap");
          if (wrap) {
            wrap.textContent = "Ошибка загрузки строк.";
          }
          if (controller && controller === openOrderModalController &&
              generation === controller.permissionGeneration && !controller.permissionLoaded) {
            if (!controller.permissionMessage) controller.permissionMessage = "Не удалось загрузить разрешение. Обновите заказ.";
            renderPartialOutboundPermission(modal, order);
          }
          if (controller === openOrderModalController && generation === controller.permissionGeneration) {
            controller.palletLoaded = false;
            renderPalletPlanControls(modal, order);
          }
        })
        .finally(function () {
          refreshInFlight = null;
        });
      return refreshInFlight;
    };
  }

  function renderOrderHuRowsTable(rows, columns, emptyText) {
    var sourceRows = Array.isArray(rows) ? rows : [];
    if (!sourceRows.length) {
      return '<div class="pc-order-line-detail-empty">' + escapeHtml(emptyText || "Нет данных") + "</div>";
    }

    var head = columns
      .map(function (column) {
        return "<th>" + escapeHtml(column.label) + "</th>";
      })
      .join("");
    var body = sourceRows
      .map(function (row) {
        return (
          "<tr>" +
          columns
            .map(function (column) {
              return "<td>" + escapeHtml(column.value(row)) + "</td>";
            })
            .join("") +
          "</tr>"
        );
      })
      .join("");
    return (
      '<div class="pc-order-line-detail-table-wrap">' +
      '<table class="pc-table pc-order-line-detail-table"><thead><tr>' +
      head +
      "</tr></thead><tbody>" +
      body +
      "</tbody></table></div>"
    );
  }

  function renderOrderLineCoverage(line, order) {
    var coverage = line && line.coverage;
    var ordered = Number(coverage && coverage.ordered_qty);
    var covered = Number(coverage && coverage.covered_qty);
    var missing = Number(coverage && coverage.missing_qty);
    if (
      !coverage ||
      typeof coverage !== "object" ||
      isNaN(ordered) ||
      isNaN(covered) ||
      isNaN(missing)
    ) {
      var hasExistingShortage = !!(line && line.shortage != null);
      var existingShortage = hasExistingShortage ? Number(line.shortage) : NaN;
      return (
        '<div class="pc-order-line-detail-empty">Точный итог покрытия недоступен.</div>' +
        (!isNaN(existingShortage)
          ? '<div class="pc-order-line-existing-shortage">Существующий серверный дефицит: ' +
            escapeHtml(formatQuantity(existingShortage)) +
            "</div>"
          : "")
      );
    }

    var toneClass = missing <= 0.000001 ? " is-covered" : " is-missing";
    var coveredLabel = "Выпущено";
    var missingLabel = "Не хватает";
    return (
      '<div class="pc-order-line-coverage-grid">' +
      '<div><span>Заказано</span><strong>' +
      escapeHtml(formatQuantity(ordered)) +
      '</strong></div><div><span>' +
      coveredLabel +
      "</span><strong>" +
      escapeHtml(formatQuantity(covered)) +
      "</strong></div>" +
      '<div class="pc-order-line-missing' +
      toneClass +
      '"><span>' +
      missingLabel +
      "</span><strong>" +
      escapeHtml(formatQuantity(missing)) +
      "</strong></div>" +
      "</div>"
    );
  }

  function formatProductionHuFate(row, order) {
    if (!row || !row.fate_label) {
      return "—";
    }

    if (String(row.fate_code || "").trim().toUpperCase() === "AWAITING_SHIPMENT") {
      return "—";
    }

    var fateOrderRef = String(row.fate_order_ref || "").trim();
    var currentOrderRef = String(order && order.order_ref ? order.order_ref : "").trim();
    var isTransferredToAnotherOrder =
      String(row.fate_code || "").trim().toUpperCase() === "SHIPPED" &&
      fateOrderRef &&
      currentOrderRef &&
      fateOrderRef !== currentOrderRef;
    var parts = [
      isTransferredToAnotherOrder ? "Передано в заказ " + fateOrderRef : String(row.fate_label),
    ];
    if (row.fate_doc_ref) {
      parts.push("OUT: " + String(row.fate_doc_ref));
    }
    if (row.fate_qty != null && !isNaN(Number(row.fate_qty))) {
      parts.push(formatQuantity(row.fate_qty));
    }
    return parts.join(" · ");
  }

  function formatProductionHuStatus(row) {
    if (
      row &&
      String(row.fate_code || "").trim().toUpperCase() === "AWAITING_SHIPMENT" &&
      String(row.fate_label || "").trim()
    ) {
      return String(row.fate_label).trim();
    }
    return translatePalletStatus(row && row.pallet_status);
  }

  function renderOrderLineDetails(line, order) {
    var huPresentation = line && line.hu_presentation && typeof line.hu_presentation === "object"
      ? line.hu_presentation
      : {};
    var operationalRows = Array.isArray(huPresentation.operational_hus)
      ? huPresentation.operational_hus
      : [];
    var productionRows = Array.isArray(huPresentation.production_tasks)
      ? huPresentation.production_tasks
      : [];
    var palletRows = operationalRows.concat(productionRows);
    var palletColumns = [
      { label: "HU", value: function (row) { return row.hu_code || "—"; } },
      {
        label: "Кол-во",
        value: function (row) {
          return row && row.qty != null ? formatQuantity(row.qty) : "—";
        },
      },
      {
        label: "Состояние",
        value: function (row) {
          return row && row.state && row.state.label ? row.state.label : "—";
        },
      },
      {
        label: "Локация",
        value: function (row) {
          return row && row.location
            ? row.location.name || row.location.code || "—"
            : "—";
        },
      },
    ];

    return (
      '<div class="pc-order-line-detail-block">' +
      '<section class="pc-order-line-detail-section"><div class="pc-order-line-detail-title">Паллеты по товару</div>' +
      renderOrderHuRowsTable(palletRows, palletColumns, "Паллеты отсутствуют") +
      "</section>" +
      '<section class="pc-order-line-detail-section pc-order-line-summary-section"><div class="pc-order-line-detail-title">Итог</div>' +
      renderOrderLineCoverage(line, order) +
      "</section>" +
      "</div>"
    );
  }

  function bindOrderLineExpansion(modal, order, lines, expandedOrderLineIds) {
    if (!modal || typeof modal.querySelectorAll !== "function") {
      return;
    }
    var sourceLines = Array.isArray(lines) ? lines : [];
    var rows = modal.querySelectorAll("[data-order-line-toggle]");
    rows.forEach(function (row) {
      function toggleRow() {
        var lineId = Number(row.getAttribute("data-order-line-toggle")) || 0;
        if (!lineId) {
          return;
        }
        expandedOrderLineIds[lineId] = !expandedOrderLineIds[lineId];
        populateOrderModalContent(modal, order, sourceLines);
      }

      row.addEventListener("click", toggleRow);
      row.addEventListener("keydown", function (event) {
        if (event.key === "Enter" || event.key === " ") {
          event.preventDefault();
          toggleRow();
        }
      });
    });
  }

  function renderOrderLinesTable(lines, order, expandedOrderLineIds) {
    var body = (Array.isArray(lines) ? lines : [])
      .map(function (line) {
        var lineId = Number(line && line.id) || 0;
        var isExpanded = !!(expandedOrderLineIds && expandedOrderLineIds[lineId]);
        var highlightState = getOrderLineHighlightState(line, order);
        var rowClass = "pc-order-line-parent-row" + (highlightState.className ? " " + highlightState.className : "");
        var detailRow = isExpanded
          ? '<tr class="pc-order-line-detail-row"><td colspan="6">' +
            renderOrderLineDetails(line, order) +
            "</td></tr>"
          : "";
        return (
          '<tr class="' +
          escapeHtml(rowClass) +
          '" title="' +
          escapeHtml(highlightState.title || "") +
          '" data-order-line-toggle="' +
          escapeHtml(String(lineId)) +
          '" tabindex="0" role="button" aria-expanded="' +
          (isExpanded ? "true" : "false") +
          '">' +
          '<td class="pc-order-line-caret-cell"><span class="pc-order-line-caret' +
          (isExpanded ? " is-expanded" : "") +
          '">▸</span></td>' +
          "<td>" +
          escapeHtml(line.item_name || "-") +
          "</td>" +
          "<td>" +
          escapeHtml(line.barcode || "-") +
          "</td>" +
          "<td>" +
          escapeHtml(line.gtin || "-") +
          "</td>" +
          "<td>" +
          escapeHtml(formatQuantity(line.qty_ordered || 0)) +
          "</td>" +
          "<td>" +
          renderLinePalletFillingBadge(line, order) +
          "</td>" +
          "</tr>" +
          detailRow
        );
      })
      .join("");

    return (
      '<div class="pc-order-lines-table-wrap">' +
      '<table class="pc-table pc-order-lines-table">' +
      "<colgroup>" +
      '<col class="pc-order-lines-col-caret" />' +
      '<col class="pc-order-lines-col-item" />' +
      '<col class="pc-order-lines-col-sku" />' +
      '<col class="pc-order-lines-col-gtin" />' +
      '<col class="pc-order-lines-col-ordered" />' +
      '<col class="pc-order-lines-col-filling" />' +
      "</colgroup>" +
      "<thead><tr>" +
      '<th aria-label="Раскрыть строку"></th>' +
      "<th>Товар</th>" +
      "<th>SKU / ШК</th>" +
      "<th>GTIN</th>" +
      "<th>Заказано</th>" +
      "<th>Наполнение</th>" +
      "</tr></thead>" +
      "<tbody>" +
      body +
      "</tbody>" +
      "</table>" +
      "</div>"
    );
  }

  function canManagePendingOrder(order) {
    return !!(
      order &&
      order.is_pending_confirmation &&
      order.management_supported &&
      deps.hasCapability &&
      deps.hasCapability("ManagePendingRequests")
    );
  }

  function permissionState(order) {
    var status = String(order && order.order_status || "").toUpperCase();
    var visible = !!(order && Number(order.id) > 0 && !order.is_pending_confirmation &&
      String(order.order_type || "").toUpperCase() === "CUSTOMER" &&
      deps.hasCapability && deps.hasCapability("ManagePartialOutbound"));
    var active = status === "IN_PROGRESS" || status === "ACCEPTED";
    return { visible: visible, active: active, checked: active && order.allow_partial_outbound === true };
  }

  function renderPartialOutboundPermission(modal, order) {
    var wrap = modal.querySelector("#partialOutboundPermissionWrap");
    if (!wrap) return;
    var state = permissionState(order);
    var controller = openOrderModalController;
    var summary = modal.querySelector("#partialOutboundPermissionSummary");
    if (summary) {
      var summaryText = !state.visible ? "" :
        controller && controller.permissionBusy ? "Частичная отгрузка: сохранение…" :
        !controller || !controller.permissionLoaded ?
          (controller && controller.permissionMessage ? "Частичная отгрузка: проверьте состояние" : "Частичная отгрузка: загрузка…") :
        !state.active ? "Частичная отгрузка: недоступна" :
        state.checked ? "Частичная отгрузка: разрешена" : "Частичная отгрузка: выключена";
      if (summary.textContent !== summaryText) summary.textContent = summaryText;
    }
    wrap.innerHTML = state.visible
      ? '<label class="pc-partial-outbound-permission">' +
        '<span>Частичная отгрузка</span>' +
        '<input type="checkbox" role="switch" id="partialOutboundPermission" aria-label="Разрешить отгрузку готовых паллет до полной готовности заказа" title="Разрешить отгрузку готовых паллет до полной готовности заказа"></label>' +
        '<div class="pc-status" role="status" id="partialOutboundPermissionStatus"></div>'
      : "";
    var checkbox = wrap.querySelector("#partialOutboundPermission");
    if (!checkbox) return;
    checkbox.checked = state.checked;
    checkbox.disabled = !state.active || !controller || !controller.permissionLoaded || controller.permissionBusy || controller.palletActive;
    var statusEl = wrap.querySelector("#partialOutboundPermissionStatus");
    statusEl.textContent = controller && controller.permissionMessage ||
      (!controller || !controller.permissionLoaded ? "Загрузка разрешения…" :
        !state.active ? "Доступно только для активного сохранённого заказа." : "Изменение сохраняется сразу.");
    checkbox.addEventListener("change", function () {
      changePartialOutboundPermission(modal, order, checkbox.checked);
    });
  }

  function changePartialOutboundPermission(modal, order, requestedValue) {
    var controller = openOrderModalController;
    var state = permissionState(order);
    if (!controller || controller.modal !== modal || controller.permissionBusy || controller.palletActive ||
        !controller.permissionLoaded || !state.visible || !state.active) return Promise.resolve();
    if (requestedValue && !window.confirm("Разрешить отгрузку готовых паллет до полной готовности заказа?")) {
      renderPartialOutboundPermission(modal, order);
      return Promise.resolve();
    }
    controller.permissionBusy = true;
    controller.permissionGeneration += 1;
    controller.permissionMessage = "Сохранение…";
    renderPartialOutboundPermission(modal, order);
    renderPalletPlanControls(modal, order);
    return fetchJson("/api/orders/" + encodeURIComponent(order.id) + "/partial-outbound-permission", {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ allow_partial_outbound: requestedValue }),
    }).then(function (result) {
      if (!result || result.ok !== true || Number(result.order_id) !== Number(order.id) ||
          typeof result.allow_partial_outbound !== "boolean" || !result.status) {
        throw new Error("INVALID_RESPONSE");
      }
      order.allow_partial_outbound = result.allow_partial_outbound;
      order.order_status = result.status;
      controller.permissionMessage = result.allow_partial_outbound ? "Ранняя отгрузка разрешена." : "Ранняя отгрузка отключена.";
    }).catch(function (error) {
      controller.permissionLoaded = false;
      controller.permissionMessage = "Не удалось сохранить. Обновите заказ, чтобы проверить фактическое значение.";
      var code = error && (error.error || error.message);
      if ((code === "INVALID_SESSION" || (error && error.status === 401)) && deps.onSessionInvalid) {
        deps.onSessionInvalid();
        controller.close();
      } else if (code === "ADMIN_REQUIRED") {
        controller.permissionMessage = "Доступ администратора отозван.";
        if (deps.refreshSession) {
          return Promise.resolve(deps.refreshSession()).then(function () {
            if (modal.isConnected) renderPartialOutboundPermission(modal, order);
          }, function () { controller.close(); });
        }
      }
    }).finally(function () {
      controller.permissionBusy = false;
      if (modal.isConnected) {
        renderPartialOutboundPermission(modal, order);
        renderPalletPlanControls(modal, order);
      }
    });
  }

  function submitPendingOrderAction(order, action) {
    var requestId = Number(order && order.request_id) || 0;
    var normalizedAction = String(action || "").trim().toLowerCase();
    if (!requestId || (normalizedAction !== "confirm" && normalizedAction !== "reject")) {
      return Promise.reject(new Error("INVALID_ORDER_REQUEST_ACTION"));
    }

    return deps.fetchJson(
      "/api/orders/requests/" + encodeURIComponent(requestId) + "/" + normalizedAction,
      { method: "POST" }
    );
  }

  // ManagePalletPlan is issued only by the protected planning API (security #267).
  // No fallback to a role, another capability, or a legacy anonymous route.
  function palletPlanState(order) {
    var status = String(order && order.order_status || "").toUpperCase();
    var type = String(order && order.order_type || "").toUpperCase();
    var visible = !!(order && !order.is_pending_confirmation && validPlanId(order.id) &&
      (type === "CUSTOMER" || type === "INTERNAL") && deps.hasCapability && deps.hasCapability("ManagePalletPlan"));
    var active = ["DRAFT", "ACCEPTED", "IN_PROGRESS"].indexOf(status) >= 0;
    return { visible: visible, plan: visible && active, remove: visible && (active || (type === "INTERNAL" && status === "SHIPPED")) };
  }

  function validPlanId(value) {
    return Number.isSafeInteger(Number(value)) && Number(value) > 0;
  }

  function currentPalletController(controller) {
    return controller === openOrderModalController && controller.modal.isConnected && palletPlanState(controller.order).visible;
  }

  function canContinuePalletAction(controller, stage) {
    if (controller !== openOrderModalController || !controller.modal.isConnected || !controller.palletActive || controller.palletStage !== stage) return false;
    if (!palletPlanState(controller.order).visible) {
      finishPalletAction(controller, "", false);
      return false;
    }
    return true;
  }

  function renderPalletPlanControls(modal, order) {
    var wrap = modal.querySelector("#orderPalletPlanActions");
    if (!wrap) return;
    var state = palletPlanState(order);
    var controller = openOrderModalController;
    if (!state.visible || !controller || controller.modal !== modal) {
      wrap.innerHTML = "";
      var preview = modal.querySelector("#orderPalletPlanPreview");
      if (preview) preview.innerHTML = "";
      var status = modal.querySelector("#orderPalletPlanStatus");
      if (status) status.textContent = "";
      return;
    }
    var blocked = !controller.palletLoaded || controller.palletActive || controller.permissionBusy;
    wrap.innerHTML = '<button type="button" class="btn btn-outline" id="orderPalletPlanBtn"' +
      (blocked || !state.plan ? " disabled" : "") + '>План паллет (производство)</button>' +
      '<button type="button" class="btn btn-outline" id="orderPalletRemoveBtn"' +
      (blocked || !state.remove ? " disabled" : "") + '>Удалить план паллет</button>';
    wrap.querySelector("#orderPalletPlanBtn").addEventListener("click", function () { beginPalletAction(controller, "plan"); });
    wrap.querySelector("#orderPalletRemoveBtn").addEventListener("click", function () { beginPalletAction(controller, "remove"); });
  }

  function palletStatus(controller, message) {
    var el = controller.modal.querySelector("#orderPalletPlanStatus");
    if (el) el.textContent = message || "";
  }

  function palletArea(controller) {
    return controller.modal.querySelector("#orderPalletPlanPreview");
  }

  function finishPalletAction(controller, message, reload) {
    controller.palletActive = false;
    controller.palletSubmitting = false;
    controller.palletStage = "idle";
    if (openOrderModalController !== controller || !controller.modal.isConnected) return;
    var closeButton = controller.modal.querySelector("#modalCloseBtn");
    if (closeButton) closeButton.disabled = false;
    palletArea(controller).innerHTML = "";
    palletStatus(controller, message);
    if (reload) controller.palletLoaded = false;
    renderPalletPlanControls(controller.modal, controller.order);
    renderPartialOutboundPermission(controller.modal, controller.order);
    if (reload) {
      return controller.refresh(true).then(function () {
        if (!currentPalletController(controller)) return;
        if (!controller.palletLoaded) {
          palletStatus(controller, message + "\nНе удалось обновить заказ. Проверьте состояние после обновления.");
        } else if (typeof controller.onPlanChanged === "function") {
          // List refresh is best-effort and must not overwrite a successful mutation result.
          return Promise.resolve().then(controller.onPlanChanged).catch(function () {
            if (currentPalletController(controller)) palletStatus(controller, message + "\nНе удалось обновить список заказов.");
          });
        }
      });
    }
  }

  function palletRequest(controller, path, body) {
    var url = "/api/orders/" + encodeURIComponent(controller.order.id) + "/production-pallets/" + path;
    // Historic production plans have exceeded the default 8s browser timeout.
    return body ? fetchJson(url, { method: "POST", timeoutMs: 120000, headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }) :
      fetchJson(url, { timeoutMs: 30000 });
  }

  function rejectPalletAction(controller, error, mutation) {
    if (openOrderModalController !== controller || !controller.modal.isConnected) return;
    var status = error && error.status;
    if (status === 401) {
      if (deps.onSessionInvalid) deps.onSessionInvalid();
      controller.close(true);
      return;
    }
    if (status === 403) {
      finishPalletAction(controller, "Недостаточно прав для управления планом паллет.", false);
      controller.palletLoaded = false;
      renderPalletPlanControls(controller.modal, controller.order);
      if (deps.refreshSession) return Promise.resolve(deps.refreshSession()).then(function () { if (controller === openOrderModalController) return controller.refresh(true); }, controller.close);
      return;
    }
    var message = error && error.message || "Неизвестная ошибка";
    return finishPalletAction(controller, "Ошибка: " + message + (mutation ? "\nРезультат операции проверьте после обновления заказа; автоматически запрос не повторяется." : ""), !!mutation);
  }

  function palletChoiceTable(rows, type) {
    if (!rows.length) return "";
    return '<div class="pc-order-line-detail-table-wrap"><table class="pc-table"><thead><tr>' +
      '<th>Выбор</th><th>HU</th><th>Товар</th><th>Кол-во</th><th>Источник</th><th>Статус</th><th>Примечание</th></tr></thead><tbody>' +
      rows.map(function (row, index) {
        var selectable = palletRowSelectable(row, type);
        var selected = selectable && (type === "remove" ? row.is_selected_by_default === true : row.selected_by_default === true);
        var note = row.disabled_reason || row.return_plan_warning || "";
        return '<tr><td><input type="checkbox" aria-label="Выбрать ' + escapeHtml(row.hu_code || "HU") + '" id="palletChoice-' + type + '-' + index + '"' +
          (selectable ? "" : " disabled") + (selected ? " checked" : "") + '></td><td>' + escapeHtml(row.hu_code || "—") +
          '</td><td>' + escapeHtml(row.item_name || "—") + '</td><td>' + escapeHtml(formatQuantity(type === "warehouse" ? row.qty : row.planned_qty)) +
          '</td><td>' + escapeHtml(row.source_order_ref || row.source_ref || row.prd_doc_ref || "—") + '</td><td>' +
          escapeHtml(translatePalletStatus(row.status)) + '</td><td>' + escapeHtml(note) + '</td></tr>';
      }).join("") + '</tbody></table></div>';
  }

  function palletRowSelectable(row, type) {
    if (!row || String(row.disabled_reason || "").trim()) return false;
    if (type === "remove") return row.is_selectable === true && validPlanId(row.pallet_id);
    if (type === "internal") return validPlanId(row.production_pallet_id);
    return !!String(row.hu_code || "").trim() && validPlanId(row.item_id) && validPlanId(row.target_order_line_id);
  }

  function selectedPalletRows(area, rows, type) {
    return rows.filter(function (row, index) {
      var box = area.querySelector("#palletChoice-" + type + "-" + index);
      return palletRowSelectable(row, type) && !!box && box.checked && !box.disabled;
    });
  }

  function palletButton(id, label, primary) {
    return '<button type="button" class="btn ' + (primary ? 'primary-btn' : 'btn-outline') + '" id="' + id + '">' + label + '</button>';
  }

  function bindPalletCancel(controller, area) {
    area.querySelector("#palletActionCancel").addEventListener("click", function () {
      if (!controller.palletSubmitting) finishPalletAction(controller, "", false);
    });
  }

  function beginPalletAction(controller, action) {
    var state = palletPlanState(controller.order);
    if (!currentPalletController(controller) || !controller.palletLoaded || controller.permissionBusy || controller.palletActive || !state[action]) return;
    controller.palletActive = true;
    controller.palletStage = action === "remove" ? "remove-loading" : "capacity";
    controller.permissionGeneration += 1; // invalidate poll responses started before this interaction
    renderPalletPlanControls(controller.modal, controller.order);
    renderPartialOutboundPermission(controller.modal, controller.order);
    if (action === "remove") return loadPalletRemoveOptions(controller);
    var lines = controller.lines.filter(function (line) { return validPlanId(line.id) && !String(line.production_pallet_group || "").trim(); });
    var area = palletArea(controller);
    palletStatus(controller, "");
    area.innerHTML = '<h3>План паллет (производство)</h3>' + (lines.length ?
      '<details><summary>Нестандартная палетизация (необязательно)</summary><div class="pc-status">Пустое поле — лимит из каталога. Значение применяется только к новым паллетам этой строки.</div>' +
      lines.map(function (line) { return '<label class="pc-pallet-capacity-row"><span>' + escapeHtml(line.item_name) + '</span><input class="form-input" id="palletCapacity-' + Number(line.id) + '" inputmode="decimal" placeholder="Максимум на палету"></label>'; }).join("") + '</details>' : "") +
      '<div class="pc-pallet-plan-buttons">' + palletButton("palletCapacityContinue", "Продолжить", true) + palletButton("palletActionCancel", "Отмена") + '</div>';
    bindPalletCancel(controller, area);
    area.querySelector("#palletCapacityContinue").addEventListener("click", function () {
      if (!canContinuePalletAction(controller, "capacity") || !palletPlanState(controller.order).plan) return;
      var capacity = [];
      for (var i = 0; i < lines.length; i++) {
        var raw = String(area.querySelector("#palletCapacity-" + Number(lines[i].id)).value || "").trim();
        if (!raw) continue;
        var qty = Number(raw.replace(",", "."));
        if (!/^\d+(?:[.,]\d+)?$/.test(raw) || !isFinite(qty) || qty <= 0) {
          palletStatus(controller, "Введите положительный максимум на палету для «" + lines[i].item_name + "»."); return;
        }
        capacity.push({ order_line_id: Number(lines[i].id), max_qty_per_hu_override: qty });
      }
      area.innerHTML = "";
      if (String(controller.order.order_type).toUpperCase() === "INTERNAL") return submitPalletAction(controller, "plan", { mode: "full", capacity_overrides: capacity });
      controller.palletStage = "coverage-loading";
      return loadPalletCoverage(controller, capacity);
    });
  }

  function loadPalletCoverage(controller, capacity) {
    palletStatus(controller, "Проверяем складские HU и внутренний выпуск…");
    return palletRequest(controller, "pre-plan-coverage-preview").then(function (preview) {
      if (!canContinuePalletAction(controller, "coverage-loading")) return;
      if (!preview || preview.ok !== true || Number(preview.order_id) !== Number(controller.order.id) ||
          typeof preview.has_warning !== "boolean" || !Array.isArray(preview.warehouse_hu_candidates) || !Array.isArray(preview.internal_planned_hu_candidates)) throw new Error("Некорректный ответ предварительной проверки.");
      var warehouse = preview.warehouse_hu_candidates;
      var internal = preview.internal_planned_hu_candidates;
      if (!preview.has_warning && !warehouse.length && !internal.length) return submitPalletAction(controller, "plan", { mode: "full", capacity_overrides: capacity });
      controller.palletStage = "coverage";
      var area = palletArea(controller);
      var message = preview.message || "Выберите доступное покрытие перед планированием.";
      var projected = Array.isArray(preview.adoptable_internal_planned_hus) ? preview.adoptable_internal_planned_hus : [];
      if (projected.length) {
        message += "\nПрогноз переноса по рекомендации сервера:" + projected.map(function (row) {
          return "\n" + row.hu_code + ": " + row.item_name + ", " + formatQuantity(row.planned_qty) + ", заказ " + row.source_order_ref + (row.will_require_reprint ? " — потребуется перепечатка в WPF" : "");
        }).join("");
      }
      palletStatus(controller, message);
      area.innerHTML = '<h3>Покрытие заказа перед планированием</h3>' +
        (preview.has_warning && Array.isArray(preview.lines) && preview.lines.length ? '<h4>Ожидаемый внутренний выпуск</h4>' +
          renderOrderHuRowsTable(preview.lines, [
            { label: "Товар", value: function (row) { return row.item_name; } },
            { label: "Заказ", value: function (row) { return row.internal_order_ref; } },
            { label: "Ожидается", value: function (row) { return formatQuantity(row.expected_qty); } },
          ]) : "") +
        (warehouse.length ? '<h4>Свободные складские HU</h4>' + palletChoiceTable(warehouse, "warehouse") : "") +
        (internal.length ? '<h4>Плановые HU из внутренних заказов</h4>' + palletChoiceTable(internal, "internal") : "") +
        (warehouse.length || internal.length ? '<div id="palletCoverageSelectionSummary" class="pc-status" role="status"></div>' : "") +
        '<div class="pc-pallet-plan-buttons">' + (warehouse.length || internal.length ? palletButton("palletApplySelected", "Применить выбранное и сформировать план", true) : "") +
        palletButton("palletPlanFull", "Сформировать план без выбранного покрытия", !warehouse.length && !internal.length) +
        (preview.has_warning ? palletButton("palletPlanSafe", "Только позиции без предупреждения") : "") + palletButton("palletActionCancel", "Отмена") + '</div>';
      bindPalletCancel(controller, area);
      function updateCoverageSelectionSummary() {
        var summary = area.querySelector("#palletCoverageSelectionSummary");
        if (!summary) return;
        var selectedWarehouse = selectedPalletRows(area, warehouse, "warehouse").map(function (row) { return row.hu_code; });
        var selectedInternal = selectedPalletRows(area, internal, "internal").map(function (row) { return Number(row.production_pallet_id); });
        summary.textContent = "Выбрано складских HU: " + new Set(selectedWarehouse).size + "; из INTERNAL: " + new Set(selectedInternal).size + ". Остаток рассчитает сервер.";
      }
      warehouse.forEach(function (row, index) { area.querySelector("#palletChoice-warehouse-" + index).addEventListener("change", updateCoverageSelectionSummary); });
      internal.forEach(function (row, index) { area.querySelector("#palletChoice-internal-" + index).addEventListener("change", updateCoverageSelectionSummary); });
      updateCoverageSelectionSummary();
      var safeButton = area.querySelector("#palletPlanSafe");
      if (safeButton) safeButton.disabled = !(Number(preview.safe_line_count) > 0);
      function bind(id, mode) {
        var button = area.querySelector("#" + id);
        if (!button) return;
        button.addEventListener("click", function () {
          if (button.disabled || !canContinuePalletAction(controller, "coverage")) return;
          var body = { mode: mode, capacity_overrides: capacity };
          if (mode === "apply_selected_coverage_then_plan") {
            body.selected_warehouse_hus = selectedPalletRows(area, warehouse, "warehouse").map(function (row) { return { hu_code: row.hu_code, item_id: Number(row.item_id), target_order_line_id: Number(row.target_order_line_id) }; });
            body.selected_internal_production_pallet_ids = selectedPalletRows(area, internal, "internal").map(function (row) { return Number(row.production_pallet_id); }).filter(function (id, index, ids) { return ids.indexOf(id) === index; });
            body.plan_remainder = true;
          }
          submitPalletAction(controller, "plan", body);
        });
      }
      bind("palletApplySelected", "apply_selected_coverage_then_plan");
      bind("palletPlanFull", "full");
      bind("palletPlanSafe", "skip_internal_supply");
    }, function (error) {
      if (!canContinuePalletAction(controller, "coverage-loading")) return;
      if (error && (error.status === 401 || error.status === 403 || error.status === 404)) return rejectPalletAction(controller, error, false);
      // Same neutral confirmation as WPF when preview cannot be read. Never submit automatically.
      controller.palletStage = "coverage-unavailable";
      var area = palletArea(controller);
      palletStatus(controller, "Не удалось проверить складские HU и ожидаемый INTERNAL-выпуск. Сформировать план без предварительной проверки?");
      area.innerHTML = '<div class="pc-pallet-plan-buttons">' + palletButton("palletPlanWithoutPreview", "Сформировать без проверки", true) + palletButton("palletActionCancel", "Отмена") + '</div>';
      bindPalletCancel(controller, area);
      area.querySelector("#palletPlanWithoutPreview").addEventListener("click", function () {
        if (canContinuePalletAction(controller, "coverage-unavailable")) submitPalletAction(controller, "plan", { mode: "full", capacity_overrides: capacity });
      });
    }).catch(function (error) { rejectPalletAction(controller, error, false); });
  }

  function loadPalletRemoveOptions(controller) {
    palletStatus(controller, "Загрузка паллет для удаления…");
    return palletRequest(controller, "cancel-plan-options").then(function (result) {
      if (!canContinuePalletAction(controller, "remove-loading")) return;
      if (!result || Number(result.order_id) !== Number(controller.order.id) || !Array.isArray(result.rows)) throw new Error("Некорректный ответ плана.");
      var rows = result.rows;
      if (!rows.length) return finishPalletAction(controller, "План паллет не найден.", false);
      controller.palletStage = "remove";
      var area = palletArea(controller);
      var available = rows.filter(function (row) { return palletRowSelectable(row, "remove"); }).length;
      area.innerHTML = '<h3>Удалить выбранные паллеты из плана</h3>' + palletChoiceTable(rows, "remove") +
        '<div class="pc-pallet-plan-buttons">' + palletButton("palletRemoveSelectAll", "Выбрать доступные") + palletButton("palletRemoveClear", "Снять выбор") +
        (available ? palletButton("palletRemoveConfirm", "Удалить выбранные", true) : "") + palletButton("palletActionCancel", "Отмена") + '</div>';
      bindPalletCancel(controller, area);
      function updateSummary() {
        palletStatus(controller, "Выбрано: " + selectedPalletRows(area, rows, "remove").length + ". Доступно: " + available + ". Защищено: " + (rows.length - available) + ".");
      }
      function setAll(value) {
        rows.forEach(function (row, index) { if (palletRowSelectable(row, "remove")) area.querySelector("#palletChoice-remove-" + index).checked = value; });
        updateSummary();
      }
      rows.forEach(function (row, index) { area.querySelector("#palletChoice-remove-" + index).addEventListener("change", updateSummary); });
      updateSummary();
      area.querySelector("#palletRemoveSelectAll").addEventListener("click", function () { setAll(true); });
      area.querySelector("#palletRemoveClear").addEventListener("click", function () { setAll(false); });
      var confirm = area.querySelector("#palletRemoveConfirm");
      if (!confirm) return;
      confirm.addEventListener("click", function () {
        if (!canContinuePalletAction(controller, "remove") || controller.palletSubmitting) return;
        var selected = selectedPalletRows(area, rows, "remove");
        if (!selected.length) { palletStatus(controller, "Выберите хотя бы одну доступную паллету."); return; }
        var returns = selected.filter(function (row) { return !!String(row.return_plan_warning || "").trim(); });
        if (returns.length && !window.confirm("Перенесённые паллеты будут возвращены в исходные INTERNAL-заказы:\n" + returns.map(function (row) { return row.hu_code + ": " + row.return_plan_warning; }).join("\n") + "\nПродолжить?")) return;
        submitPalletAction(controller, "remove", { pallet_ids: selected.map(function (row) { return Number(row.pallet_id); }) });
      });
    }).catch(function (error) { rejectPalletAction(controller, error, false); });
  }

  function submitPalletAction(controller, action, body) {
    if (!currentPalletController(controller) || !controller.palletActive || controller.palletSubmitting || !palletPlanState(controller.order)[action]) return;
    controller.palletSubmitting = true;
    controller.palletStage = "submitting";
    var closeButton = controller.modal.querySelector("#modalCloseBtn");
    if (closeButton) closeButton.disabled = true;
    palletArea(controller).innerHTML = "";
    palletStatus(controller, action === "plan" ? "Формируем план…" : "Удаляем выбранные паллеты…");
    return palletRequest(controller, action === "plan" ? "plan" : "cancel-plan", body).then(function (result) {
      var message;
      if (action === "plan") {
        if (!result || Number(result.order_id) !== Number(controller.order.id) || result.mode !== body.mode || typeof result.production_required !== "boolean") throw new Error("Сервер не подтвердил режим планирования.");
        message = result.message || "План обработан.";
        if (result.production_required) {
          // The server provides a per-call new pallet count only for coverage/adoption modes.
          var hasNewCount = result.mode === "apply_selected_coverage_then_plan" || result.mode === "adopt_internal_then_plan";
          message += "\n" + (hasNewCount ? "Новых паллет: " + formatQuantity(result.newly_planned_pallet_count) + "; всего в плане: " : "Всего в плане: ")
            + formatQuantity(result.planned_pallet_count) + "; осталось наполнить: " + formatQuantity(result.remaining_qty);
        }
        if (result.adopted_pallet_count > 0) message += "\nПеренесено из INTERNAL: " + result.adopted_pallet_count + " HU, " + formatQuantity(result.adopted_qty);
        if (Array.isArray(result.reprint_required_hus) && result.reprint_required_hus.length) message += "\nТребуют перепечатки в WPF: " + result.reprint_required_hus.map(function (row) { return row.hu_code; }).join(", ");
        if (result.bound_warehouse_hu_count > 0) message += "\nПривязано складских HU: " + result.bound_warehouse_hu_count + ", количество " + formatQuantity(result.bound_warehouse_qty);
        if (Array.isArray(result.skipped_lines) && result.skipped_lines.length) message += "\nПропущенные позиции: " + result.skipped_lines.map(function (line) {
          var reason = line.skipped_reason === "mixed_group_contains_expected_internal_supply" ? "группа общего HU пропущена целиком" : line.skipped_reason === "expected_internal_supply" ? "ожидается внутренний выпуск" : line.skipped_reason;
          return line.item_name + (reason ? " — " + reason : "");
        }).join("; ");
        if (Array.isArray(result.adoption_skipped_candidates) && result.adoption_skipped_candidates.length) message += "\nНе перенесены HU: " + result.adoption_skipped_candidates.map(function (row) { return row.hu_code + (row.skip_reason ? " — " + row.skip_reason : ""); }).join("; ");
      } else {
        if (!result || result.success !== true || !Array.isArray(result.removed_pallet_ids) || !Array.isArray(result.skipped_pallet_ids)) throw new Error("Сервер не подтвердил удаление выбранных паллет.");
        message = (result.message || "План обработан.") + "\nУбрано паллет: " + result.removed_pallet_count + "; строк: " + result.removed_line_count;
        if (result.skipped_pallet_ids.length) message += "\nПропущены pallet_id: " + result.skipped_pallet_ids.join(", ");
      }
      return finishPalletAction(controller, message, true);
    }).catch(function (error) { rejectPalletAction(controller, error, true); });
  }

  function renderExcelPreview(preview) {
    var lines = Array.isArray(preview.lines) ? preview.lines : [];
    return '<table class="pc-table"><thead><tr><th>Выбрать</th><th>Товар</th><th>GTIN</th><th>Кол-во</th></tr></thead><tbody>' +
      lines.map(function (line) {
        return '<tr><td><input type="checkbox" data-excel-line="' + Number(line.order_line_id) + '" checked></td><td>' +
          escapeHtml(line.item_name) + '</td><td>' + escapeHtml(line.gtin) + '</td><td>' +
          escapeHtml(String(line.qty)) + '</td></tr>';
      }).join('') + '</tbody></table>' +
      '<button type="button" class="btn primary-btn" data-excel-confirm>Скачать Excel</button> ' +
      '<button type="button" class="btn btn-outline" data-excel-cancel>Отмена</button>';
  }

  function bindExcelExport(modal, order) {
    var button = modal.querySelector('#orderExcelBtn');
    var previewArea = modal.querySelector('#orderExcelPreview');
    var status = modal.querySelector('#orderExcelStatus');
    if (!button || !previewArea || !status) return;
    var baseUrl = '/api/orders/' + encodeURIComponent(order.id) + '/marking/';
    button.addEventListener('click', function () {
      button.disabled = true;
      status.textContent = 'Загрузка предпросмотра...';
      fetchJson(baseUrl + 'preview').then(function (preview) {
        if (!modal.isConnected) return;
        status.textContent = preview.lines && preview.lines.length ? '' : 'Нет строк для Excel ЧЗ.';
        if (!preview.lines || !preview.lines.length) return;
        previewArea.innerHTML = renderExcelPreview(preview);
        previewArea.querySelector('[data-excel-cancel]').addEventListener('click', function () { previewArea.innerHTML = ''; });
        var confirm = previewArea.querySelector('[data-excel-confirm]');
        confirm.addEventListener('click', function () {
          var ids = Array.prototype.filter.call(previewArea.querySelectorAll('[data-excel-line]'), function (box) {
            return box.checked;
          }).map(function (box) { return Number(box.getAttribute('data-excel-line')); });
          if (!ids.length) { status.textContent = 'Выберите хотя бы одну строку.'; return; }
          confirm.disabled = true;
          status.textContent = 'Формирование Excel...';
          fetch(baseUrl + 'export', {
            method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ selected_line_ids: ids, snapshot: preview.snapshot })
          }).then(function (response) {
            if (!response.ok) return response.json().then(function (payload) { throw new Error(payload.error || payload.message || 'Ошибка Excel'); });
            return response.blob();
          }).then(function (blob) {
            if (!modal.isConnected) return;
            var url = URL.createObjectURL(blob);
            var link = document.createElement('a');
            link.href = url; link.download = 'chestny_znak_order_' + Number(order.id) + '.xlsx';
            document.body.appendChild(link); link.click(); document.body.removeChild(link);
            setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
            status.textContent = 'Excel сформирован. Данные не изменены.';
          }).catch(function (error) {
            status.textContent = error.message + ' Данные не изменены; можно повторить запрос.';
          }).then(function () { confirm.disabled = false; });
        });
      }).catch(function (error) { status.textContent = error.message; })
        .then(function () { button.disabled = false; });
    });
  }

  function openOrderModal(order, onSubmitted) {
    var isPending = order && order.is_pending_confirmation;
    var canManage = canManagePendingOrder(order);

    var modal = document.createElement("div");
    modal.className = "pc-modal";
    modal.innerHTML =
      '<div class="pc-modal-card pc-order-modal-card pc-order-details-card">' +
      '  <div class="pc-modal-header">' +
      '    <div class="pc-modal-title">Заказ ' +
      escapeHtml(order.order_ref || "-") +
      ' <span id="orderReadinessBadge"></span></div>' +
      '    <button class="btn btn-outline" type="button" id="modalCloseBtn">Закрыть</button>' +
      "  </div>" +
      '  <div class="pc-order-details-overview">' +
      '    <div class="pc-order-details-meta">' +
      '  <div class="pc-status">Тип: ' +
      escapeHtml(getOrderTypeLabel(order.order_type)) +
      " · Контрагент: " +
      escapeHtml(order.partner_name || "-") +
      "</div>" +
      '  <div class="pc-status" id="orderDatesStatus">План: ' +
      escapeHtml(formatDate(order.due_date)) +
      " · Факт: " +
      escapeHtml(formatDate(order.shipped_at)) +
      "</div>" +
      '  <div class="pc-status">Комментарий: ' +
      escapeHtml(order && order.comment ? order.comment : "-") +
      "</div>" +
      '  <div class="pc-order-status-box">' +
      '    <div class="pc-status">' +
      (isPending
        ? canManage
          ? "Заявка ожидает решения администратора."
          : "Заказ ожидает подтверждения."
        : "Статус формируется автоматически по выпуску и отгрузке.") +
      "</div>" +
      "  </div>" +
      '    </div>' +
      (!isPending
        ? '    <details class="pc-order-management" id="orderManagementPanel" open>' +
          '      <summary class="pc-order-management-toggle">Управление заказом' +
          '        <span id="partialOutboundPermissionSummary" class="pc-order-permission-summary" role="status"></span></summary>' +
          '      <div class="pc-order-management-body">' +
          '        <button class="btn btn-outline" type="button" id="orderExcelBtn">Сформировать Excel ЧЗ</button>' +
          '        <div id="orderPalletPlanActions" class="pc-pallet-plan-actions"></div>' +
          '        <div id="partialOutboundPermissionWrap" class="pc-order-permission-panel"></div>' +
          '      </div>' +
          '    </details>'
        : '') +
      '  </div>' +
      (!isPending ? '<div id="orderExcelStatus" class="pc-status pc-order-excel-status" role="status"></div><div id="orderExcelPreview" class="pc-order-excel-preview"></div>' : '') +
      (!isPending ? '<div id="orderPalletPlanStatus" class="pc-status pc-pallet-plan-status" role="status"></div><section id="orderPalletPlanPreview" class="pc-pallet-plan-preview"></section>' : '') +
      '  <div id="orderLinesWrap" class="pc-status" style="margin-top:12px;">Загрузка строк...</div>' +
      (canManage
        ? '  <div class="pc-modal-footer">' +
          '    <button class="btn btn-outline" type="button" id="pendingRejectBtn">Отклонить</button>' +
          '    <button class="btn primary-btn" type="button" id="pendingConfirmBtn">Подтвердить</button>' +
          '    <div class="pc-status" id="pendingManagementStatus"></div>' +
          "  </div>"
        : "") +
      "</div>";
    document.body.appendChild(modal);

    var closed = false;
    var disposeDismiss = function () {};

    function close(force) {
      if (closed) {
        return;
      }
      // Do not allow closing and reopening the same order to double-submit an in-flight write.
      if (force !== true && openOrderModalController && openOrderModalController.modal === modal && openOrderModalController.palletSubmitting) return;
      closed = true;
      disposeDismiss();
      if (openOrderModalController && openOrderModalController.modal === modal) {
        clearOpenOrderModalController();
      }
      if (modal.parentNode) {
        modal.parentNode.removeChild(modal);
      }
    }

    disposeDismiss = bindModalDismiss(modal, close);

    var closeBtn = modal.querySelector("#modalCloseBtn");
    if (closeBtn) {
      closeBtn.addEventListener("click", close);
    }

    function managePending(action) {
      var requestId = Number(order && order.request_id) || 0;
      var statusEl = modal.querySelector("#pendingManagementStatus");
      var confirmBtn = modal.querySelector("#pendingConfirmBtn");
      var rejectBtn = modal.querySelector("#pendingRejectBtn");
      if (!requestId) {
        return;
      }
      if (action === "reject" && !window.confirm("Отклонить эту заявку?")) {
        return;
      }
      if (confirmBtn) confirmBtn.disabled = true;
      if (rejectBtn) rejectBtn.disabled = true;
      if (statusEl) statusEl.textContent = action === "confirm" ? "Подтверждение..." : "Отклонение...";
      submitPendingOrderAction(order, action)
        .then(function () {
          if (typeof onSubmitted === "function") {
            onSubmitted();
          }
          close();
        })
        .catch(function (error) {
          var code = error && error.message ? error.message : "REQUEST_FAILED";
          if (code === "ORDER_REQUEST_ALREADY_RESOLVED") {
            if (typeof onSubmitted === "function") onSubmitted();
            close();
            return;
          }
          if (code === "UNAUTHORIZED" && deps.onSessionInvalid) {
            deps.onSessionInvalid();
            close();
            return;
          }
          if (code === "MANAGE_PENDING_REQUESTS_REQUIRED" && deps.refreshSession) {
            deps.refreshSession();
          }
          if (statusEl) statusEl.textContent = "Ошибка: " + code;
          if (confirmBtn) confirmBtn.disabled = false;
          if (rejectBtn) rejectBtn.disabled = false;
        });
    }

    var confirmPendingBtn = modal.querySelector("#pendingConfirmBtn");
    if (confirmPendingBtn) {
      confirmPendingBtn.addEventListener("click", function () { managePending("confirm"); });
    }
    var rejectPendingBtn = modal.querySelector("#pendingRejectBtn");
    if (rejectPendingBtn) {
      rejectPendingBtn.addEventListener("click", function () { managePending("reject"); });
    }

    var refreshOrderModalContent = createOrderModalRefreshHandler(modal, order);
    openOrderModalController = {
      orderId: order.id,
      modal: modal,
      order: order,
      lines: [],
      expandedOrderLineIds: {},
      permissionLoaded: false,
      permissionBusy: false,
      permissionGeneration: 0,
      permissionMessage: "",
      palletLoaded: false,
      palletActive: false,
      palletSubmitting: false,
      palletStage: "idle",
      onPlanChanged: onSubmitted,
      refresh: refreshOrderModalContent,
      close: close,
    };

    bindExcelExport(modal, order);
    renderPartialOutboundPermission(modal, order);
    renderPalletPlanControls(modal, order);
    refreshOrderModalContent();
  }

  window.FlowStockPcOrderModal = {
    init: init,
    renderExcelPreview: renderExcelPreview,
    bindExcelExport: bindExcelExport,
    openOrderModal: openOrderModal,
    renderOrderLinesTable: renderOrderLinesTable,
    getOrderModalContentUpdates: getOrderModalContentUpdates,
    applyOrderModalContentUpdates: applyOrderModalContentUpdates,
    refreshOpenOrderModalIfNeeded: refreshOpenOrderModalIfNeeded,
    clearOpenOrderModalController: clearOpenOrderModalController,
    hasOpenOrderModal: hasOpenOrderModal,
    getOpenOrderModalController: getOpenOrderModalController,
    canManagePendingOrder: canManagePendingOrder,
    submitPendingOrderAction: submitPendingOrderAction,
    permissionState: permissionState,
    palletPlanState: palletPlanState,
    __setOpenOrderModalControllerForTest: setOpenOrderModalControllerForTest,
  };
})();
