"use strict";

const MAX_URI_LENGTH = 4096;
const MENU_OPEN_PAGE = "siderow-open-page";
const MENU_OPEN_LINK = "siderow-open-link";

function isSupportedHttpUrl(raw) {
  if (typeof raw !== "string" || raw.length === 0 || raw.length > MAX_URI_LENGTH) {
    return false;
  }
  try {
    const parsed = new URL(raw);
    return parsed.protocol === "https:" || parsed.protocol === "http:";
  } catch {
    return false;
  }
}

function buildPlayUri(rawUrl, title) {
  if (!isSupportedHttpUrl(rawUrl)) return null;
  const params = new URLSearchParams();
  params.set("url", rawUrl);
  if (typeof title === "string" && title.trim().length > 0) {
    params.set("title", title.trim().slice(0, 140));
  }
  const uri = `siderow://play?${params.toString()}`;
  return uri.length <= MAX_URI_LENGTH ? uri : null;
}

function launchUri(tabId, uri) {
  if (!uri || typeof tabId !== "number") return;
  chrome.tabs.update(tabId, { url: uri });
}

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: MENU_OPEN_PAGE,
      title: "Open this page in SideRow",
      contexts: ["page", "video"]
    });
    chrome.contextMenus.create({
      id: MENU_OPEN_LINK,
      title: "Open link in SideRow",
      contexts: ["link"]
    });
  });
});

chrome.contextMenus.onClicked.addListener((info, tab) => {
  if (!tab || typeof tab.id !== "number") return;
  const target = info.menuItemId === MENU_OPEN_LINK ? info.linkUrl : (info.srcUrl || info.pageUrl);
  const uri = buildPlayUri(target, info.menuItemId === MENU_OPEN_PAGE ? tab.title : "");
  if (uri) launchUri(tab.id, uri);
});
