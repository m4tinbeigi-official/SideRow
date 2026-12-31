"use strict";

const MAX_URI_LENGTH = 4096;
const tabUrlEl = document.getElementById("tabUrl");
const openBtn = document.getElementById("openBtn");
const joinBtn = document.getElementById("joinBtn");
const playWithRoomBtn = document.getElementById("playWithRoomBtn");
const roomCodeInput = document.getElementById("roomCode");
const statusEl = document.getElementById("status");

let currentTab = null;

function isHttpUrl(raw) {
  if (typeof raw !== "string" || raw.length === 0 || raw.length > MAX_URI_LENGTH) return false;
  try {
    const parsed = new URL(raw);
    return parsed.protocol === "https:" || parsed.protocol === "http:";
  } catch {
    return false;
  }
}

function sanitizeRoomCode(raw) {
  if (typeof raw !== "string") return null;
  const trimmed = raw.trim();
  if (trimmed.length === 0 || trimmed.length > 2048) return null;
  if (/[\s\u0000-\u001f\u007f]/.test(trimmed)) return null;
  return trimmed;
}

function buildPlayUri(url, title, roomCode) {
  if (!isHttpUrl(url)) return null;
  const params = new URLSearchParams();
  params.set("url", url);
  if (title && title.trim()) params.set("title", title.trim().slice(0, 140));
  const cleanRoom = sanitizeRoomCode(roomCode);
  if (cleanRoom) params.set("room", cleanRoom);
  const uri = `siderow://play?${params.toString()}`;
  return uri.length <= MAX_URI_LENGTH ? uri : null;
}

function buildJoinUri(roomCode) {
  const cleanRoom = sanitizeRoomCode(roomCode);
  if (!cleanRoom) return null;
  const uri = `siderow://join?code=${encodeURIComponent(cleanRoom)}`;
  return uri.length <= MAX_URI_LENGTH ? uri : null;
}

function setStatus(text) {
  statusEl.textContent = text;
}

function openDeepLink(uri, message) {
  if (!uri || !currentTab || typeof currentTab.id !== "number") return;
  chrome.tabs.update(currentTab.id, { url: uri });
  setStatus(message);
}

chrome.tabs.query({ active: true, currentWindow: true }, (tabs) => {
  currentTab = tabs && tabs[0] ? tabs[0] : null;
  if (currentTab && isHttpUrl(currentTab.url)) {
    tabUrlEl.textContent = currentTab.url;
    openBtn.disabled = false;
    playWithRoomBtn.disabled = false;
  } else {
    tabUrlEl.textContent = "No supported HTTP or HTTPS page detected.";
    openBtn.disabled = true;
    playWithRoomBtn.disabled = true;
  }
});

openBtn.addEventListener("click", () => {
  const uri = buildPlayUri(currentTab && currentTab.url, currentTab && currentTab.title, "");
  openDeepLink(uri, "Opening current page in SideRow.");
});

joinBtn.addEventListener("click", () => {
  const uri = buildJoinUri(roomCodeInput.value);
  if (!uri) {
    setStatus("Enter a valid room code without spaces.");
    return;
  }
  openDeepLink(uri, "Launching SideRow room invite.");
});

playWithRoomBtn.addEventListener("click", () => {
  const code = sanitizeRoomCode(roomCodeInput.value);
  if (!code) {
    setStatus("Enter a valid room code first.");
    return;
  }
  const uri = buildPlayUri(currentTab && currentTab.url, currentTab && currentTab.title, code);
  openDeepLink(uri, "Opening page with room code in SideRow.");
});
