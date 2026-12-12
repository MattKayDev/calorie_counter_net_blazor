(function () {
    let scanner = null;
    let isRunning = false;
    let activeSessionId = 0;
    let currentElementId = null;
    const activeStreams = new Set();

    // Track every MediaStream opened via getUserMedia so we can ALWAYS stop every track
    // even if Blazor removes the <video> DOM node before html5-qrcode finishes stopping.
    if (typeof navigator !== 'undefined'
        && navigator.mediaDevices
        && typeof navigator.mediaDevices.getUserMedia === 'function'
        && !navigator.mediaDevices.__ctWrapped) {
        const origGetUserMedia = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
        navigator.mediaDevices.__ctWrapped = true;
        navigator.mediaDevices.getUserMedia = async function (constraints) {
            const stream = await origGetUserMedia(constraints);
            if (stream) {
                activeStreams.add(stream);
            }
            return stream;
        };
    }

    function stopAllVideoTracks(elementId) {
        activeStreams.forEach((stream) => {
            try {
                if (stream && typeof stream.getTracks === 'function') {
                    stream.getTracks().forEach((track) => {
                        try { track.stop(); } catch { }
                    });
                }
            } catch { }
        });
        activeStreams.clear();

        try {
            const container = elementId ? document.getElementById(elementId) : null;
            const videos = container ? container.querySelectorAll('video') : document.querySelectorAll('video');
            videos.forEach((video) => {
                try {
                    const stream = video.srcObject;
                    if (stream && typeof stream.getTracks === 'function') {
                        stream.getTracks().forEach((track) => {
                            try { track.stop(); } catch { }
                        });
                    }
                    video.pause();
                    video.srcObject = null;
                } catch { }
            });
        } catch { }
    }

    if (typeof window !== 'undefined') {
        window.addEventListener('pagehide', () => stopAllVideoTracks(currentElementId));
    }

    window.barcodeBridge = {
        start: async function (elementId, dotNetRef) {
            const mySession = ++activeSessionId;
            await this.stopInternal(false);
            if (mySession !== activeSessionId) return;

            if (typeof Html5Qrcode === 'undefined') {
                throw new Error('Barcode scanner library not loaded.');
            }
            if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
                throw new Error('Camera access requires HTTPS and a supported browser. If launched from the Home Screen, check Safari camera permissions in Settings.');
            }

            currentElementId = elementId;
            const localScanner = new Html5Qrcode(elementId);
            scanner = localScanner;
            isRunning = true;

            const scanConfig = {
                fps: 10,
                qrbox: { width: 250, height: 150 },
                aspectRatio: 1.5
            };
            const onSuccess = async (decodedText) => {
                if (!isRunning || mySession !== activeSessionId) return;
                isRunning = false;
                await window.barcodeBridge.stop();
                await dotNetRef.invokeMethodAsync('OnBarcodeScanned', decodedText);
            };
            const onError = () => { /* ignore per-frame scan misses */ };

            try {
                try {
                    await localScanner.start({ facingMode: 'environment' }, scanConfig, onSuccess, onError);
                } catch (rearErr) {
                    if (mySession !== activeSessionId) {
                        await this.cleanupInstance(localScanner, elementId);
                        return;
                    }
                    const rearMsg = (rearErr && rearErr.message) ? String(rearErr.message) : String(rearErr || '');
                    if (rearMsg.includes('NotAllowedError') || rearMsg.includes('Permission') || rearMsg.includes('denied')) {
                        throw rearErr;
                    }
                    // Fallback to front/default camera on devices without a rear camera
                    await localScanner.start({ facingMode: 'user' }, scanConfig, onSuccess, onError);
                }

                // If stop() was called while start() was awaiting camera init, tear down immediately
                if (mySession !== activeSessionId) {
                    await this.cleanupInstance(localScanner, elementId);
                }
            } catch (err) {
                isRunning = false;
                await this.cleanupInstance(localScanner, elementId);
                if (mySession !== activeSessionId) return;
                const msg = (err && err.message) ? String(err.message) : String(err || '');
                if (msg.includes('NotAllowedError') || msg.includes('Permission') || msg.includes('denied')) {
                    throw new Error('Camera permission was denied. On iPhone/iPad, allow Camera access for this site in Settings → Safari → Camera and try again.');
                }
                throw err;
            }
        },

        cleanupInstance: async function (instance, elementId) {
            // Stop tracked MediaStreams FIRST before clearing DOM nodes
            stopAllVideoTracks(elementId);
            if (instance) {
                try {
                    if (instance.isScanning) {
                        await instance.stop();
                    }
                } catch { }
                try {
                    instance.clear();
                } catch { }
                if (scanner === instance) {
                    scanner = null;
                }
            }
            stopAllVideoTracks(elementId);
        },

        stopInternal: async function (bumpSession) {
            if (bumpSession) {
                activeSessionId++;
            }
            isRunning = false;
            const instance = scanner;
            const elemId = currentElementId;
            scanner = null;
            currentElementId = null;
            await this.cleanupInstance(instance, elemId);
        },

        stop: async function () {
            await this.stopInternal(true);
        }
    };

    window.fileDownloadBridge = {
        downloadBase64: function (fileName, contentType, base64) {
            const link = document.createElement('a');
            link.download = fileName;
            link.href = `data:${contentType};base64,${base64}`;
            document.body.appendChild(link);
            link.click();
            document.body.removeChild(link);
        }
    };

    const ACCENT_META_COLORS = {
        'royal-blue': '#2563eb',
        'green': '#16a34a',
        'purple': '#7c3aed',
        'orange': '#ea580c',
        'red': '#dc2626',
        'teal': '#0d9488',
        'rose': '#db2777',
        'indigo': '#4f46e5'
    };

    const ACCENT_META_COLORS_DARK = {
        'royal-blue': '#1d4ed8',
        'green': '#14532d',
        'purple': '#5b21b6',
        'orange': '#c2410c',
        'red': '#991b1b',
        'teal': '#115e59',
        'rose': '#9d174d',
        'indigo': '#3730a3'
    };

    window.themeBridge = {
        apply: function (mode, accent) {
            const theme = mode === 'dark' ? 'dark' : 'light';
            const scheme = ACCENT_META_COLORS[accent] ? accent : 'royal-blue';
            document.documentElement.setAttribute('data-theme', theme);
            document.documentElement.setAttribute('data-accent', scheme);
            try {
                localStorage.setItem('ct-theme', theme);
                localStorage.setItem('ct-accent', scheme);
            } catch { }
            const meta = document.querySelector('meta[name="theme-color"]');
            if (meta) meta.setAttribute('content', theme === 'dark' ? ACCENT_META_COLORS_DARK[scheme] : ACCENT_META_COLORS[scheme]);
        }
    };

    // Apply cached theme & accent immediately on script load to avoid flash
    try {
        const savedTheme = localStorage.getItem('ct-theme') || 'light';
        const savedAccent = localStorage.getItem('ct-accent') || 'royal-blue';
        window.themeBridge.apply(savedTheme, savedAccent);
    } catch { }

    window.pwaUpdateBridge = {
        watchForUpdates: async function (dotNetRef) {
            if (!('serviceWorker' in navigator)) return;
            try {
                const reg = await navigator.serviceWorker.getRegistration();
                if (!reg) return;

                let allowNotify = !!window.__ctHadInitialController;
                const notify = () => {
                    if (!allowNotify) return;
                    try {
                        Promise.resolve(dotNetRef.invokeMethodAsync('OnUpdateReady')).catch(() => { });
                    } catch { }
                };

                if (reg.waiting && allowNotify) {
                    notify();
                }

                reg.addEventListener('updatefound', () => {
                    const installing = reg.installing;
                    if (!installing) return;
                    installing.addEventListener('statechange', () => {
                        if (installing.state === 'installed' && navigator.serviceWorker.controller && allowNotify) {
                            notify();
                        }
                    });
                });

                // On first-ever load, ignore the initial SW activation; only watch for *future* updates when returning to the app
                document.addEventListener('visibilitychange', () => {
                    if (document.visibilityState === 'visible') {
                        allowNotify = true;
                        reg.update().catch(() => { });
                    }
                });
            } catch {
                // ignore in dev or restricted contexts
            }
        },

        checkForUpdate: async function () {
            if (!('serviceWorker' in navigator)) {
                return { updateAvailable: false, isSupported: false, message: 'Service workers are not supported in this browser.' };
            }

            try {
                const reg = await navigator.serviceWorker.getRegistration();
                if (!reg) {
                    return { updateAvailable: false, isSupported: false, message: 'Offline service worker is not active yet.' };
                }

                // If an update is already waiting, report immediately
                if (reg.waiting) {
                    return { updateAvailable: true, isSupported: true, message: 'A new version is downloaded and ready to install!' };
                }

                await reg.update();

                if (reg.waiting) {
                    return { updateAvailable: true, isSupported: true, message: 'A new version is downloaded and ready to install!' };
                }

                if (reg.installing) {
                    const worker = reg.installing;
                    const becameInstalled = await new Promise((resolve) => {
                        const timer = setTimeout(() => resolve(false), 8000);
                        worker.addEventListener('statechange', () => {
                            if (worker.state === 'installed' && navigator.serviceWorker.controller) {
                                clearTimeout(timer);
                                resolve(true);
                            } else if (worker.state === 'redundant') {
                                clearTimeout(timer);
                                resolve(false);
                            }
                        });
                    });

                    if (becameInstalled || reg.waiting) {
                        return { updateAvailable: true, isSupported: true, message: 'A new version is downloaded and ready to install!' };
                    }
                }

                return { updateAvailable: false, isSupported: true, message: 'You are up to date with the latest version.' };
            } catch (err) {
                return { updateAvailable: false, isSupported: true, message: 'Could not check for updates right now (offline or network error).' };
            }
        },

        applyUpdate: async function () {
            if (window.sqliteBridge && window.sqliteBridge.flushAll) {
                try {
                    await window.sqliteBridge.flushAll();
                } catch { }
            }

            if (!('serviceWorker' in navigator)) {
                window.location.reload();
                return;
            }

            const reg = await navigator.serviceWorker.getRegistration();
            if (reg && reg.waiting) {
                let reloaded = false;
                navigator.serviceWorker.addEventListener('controllerchange', () => {
                    if (!reloaded) {
                        reloaded = true;
                        window.location.reload();
                    }
                });
                reg.waiting.postMessage({ type: 'SKIP_WAITING' });
                setTimeout(() => {
                    if (!reloaded) {
                        reloaded = true;
                        window.location.reload();
                    }
                }, 2500);
            } else {
                window.location.reload();
            }
        }
    };

    window.connectivityBridge = {
        isOnline: function () {
            return typeof navigator === 'undefined' ? true : navigator.onLine !== false;
        },
        watch: function (dotNetRef) {
            if (window.__ctConnectivityAttached) return;
            window.__ctConnectivityAttached = true;

            const notify = () => {
                try {
                    dotNetRef.invokeMethodAsync('OnConnectivityChanged', navigator.onLine !== false);
                } catch { }
            };

            window.addEventListener('online', notify);
            window.addEventListener('offline', notify);
            document.addEventListener('visibilitychange', () => {
                if (document.visibilityState === 'visible') {
                    try {
                        dotNetRef.invokeMethodAsync('OnAppResumed');
                    } catch { }
                }
            });
            notify();
        }
    };

    window.localStorageBridge = {
        getItem: function (key) {
            try { return window.localStorage.getItem(key); } catch { return null; }
        },
        setItem: function (key, value) {
            try { window.localStorage.setItem(key, value); } catch { }
        },
        removeItem: function (key) {
            try { window.localStorage.removeItem(key); } catch { }
        }
    };

    window.clipboardBridge = {
        copyText: async function (text) {
            try {
                if (navigator.clipboard && navigator.clipboard.writeText) {
                    await navigator.clipboard.writeText(text);
                    return true;
                }
            } catch { }
            try {
                const ta = document.createElement('textarea');
                ta.value = text;
                ta.style.position = 'fixed';
                ta.style.opacity = '0';
                document.body.appendChild(ta);
                ta.select();
                document.execCommand('copy');
                document.body.removeChild(ta);
                return true;
            } catch {
                return false;
            }
        }
    };

    window.pwaInstallBridge = {
        isIosDevice: function () {
            try {
                const ua = navigator.userAgent || '';
                return /iPad|iPhone|iPod/.test(ua)
                    || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
            } catch {
                return false;
            }
        },
        isStandaloneOrTwa: function () {
            try {
                if (window.navigator.standalone === true) return true;
                if (window.matchMedia && window.matchMedia('(display-mode: standalone)').matches) return true;
                if (typeof document !== 'undefined' && document.referrer && document.referrer.startsWith('android-app://')) return true;
                return false;
            } catch {
                return false;
            }
        },
        scrollToElement: function (elementId) {
            try {
                const el = document.getElementById(elementId);
                if (el) {
                    el.scrollIntoView({ behavior: 'smooth', block: 'start' });
                }
            } catch { }
        },
        isIosSafariNonStandalone: function () {
            try {
                if (!this.isIosDevice()) return false;
                const ua = navigator.userAgent || '';

                // Exclude third-party iOS browsers where Add to Home Screen works differently or isn't Safari
                const isOtherIosBrowser = /CriOS|FxiOS|EdgiOS|OPiOS|DuckDuckGo/.test(ua);
                if (isOtherIosBrowser) return false;

                return !this.isStandaloneOrTwa();
            } catch {
                return false;
            }
        }
    };

    function urlBase64ToUint8Array(base64String) {
        const padding = '='.repeat((4 - (base64String.length % 4)) % 4);
        const base64 = (base64String + padding).replace(/-/g, '+').replace(/_/g, '/');
        const rawData = window.atob(base64);
        const outputArray = new Uint8Array(rawData.length);
        for (let i = 0; i < rawData.length; ++i) {
            outputArray[i] = rawData.charCodeAt(i);
        }
        return outputArray;
    }

    function arrayBufferToBase64Url(buffer) {
        if (!buffer) return '';
        const bytes = new Uint8Array(buffer);
        let binary = '';
        for (let i = 0; i < bytes.byteLength; i++) {
            binary += String.fromCharCode(bytes[i]);
        }
        return window.btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
    }

    window.notificationBridge = {
        getCapabilityJson: async function () {
            const requiresIosHomeScreen = window.pwaInstallBridge.isIosSafariNonStandalone();
            const isSupported = typeof Notification !== 'undefined';
            const permission = isSupported ? Notification.permission : 'unsupported';
            let hasPushSubscription = false;
            try {
                if ('serviceWorker' in navigator && 'PushManager' in window) {
                    const reg = await navigator.serviceWorker.getRegistration();
                    if (reg && reg.pushManager) {
                        const sub = await reg.pushManager.getSubscription();
                        hasPushSubscription = !!sub;
                    }
                }
            } catch { }
            return JSON.stringify({ isSupported, requiresIosHomeScreen, permission, hasPushSubscription });
        },

        requestPermission: async function () {
            if (typeof Notification === 'undefined') return 'unsupported';
            try {
                return await Notification.requestPermission();
            } catch {
                return 'denied';
            }
        },

        showNotification: async function (title, body) {
            if (typeof Notification === 'undefined' || Notification.permission !== 'granted') return false;
            try {
                if ('serviceWorker' in navigator) {
                    const reg = await navigator.serviceWorker.getRegistration();
                    if (reg && reg.showNotification) {
                        await reg.showNotification(title, {
                            body: body,
                            icon: 'icon-192.png',
                            badge: 'favicon.png',
                            tag: 'ct-daily-reminder'
                        });
                        return true;
                    }
                }
                new Notification(title, { body: body, icon: 'icon-192.png' });
                return true;
            } catch {
                return false;
            }
        },

        subscribePushJson: async function (vapidPublicKey) {
            if (!vapidPublicKey || !('serviceWorker' in navigator) || !('PushManager' in window)) return null;
            try {
                const reg = await navigator.serviceWorker.ready;
                if (!reg || !reg.pushManager) return null;
                let sub = await reg.pushManager.getSubscription();
                if (!sub) {
                    sub = await reg.pushManager.subscribe({
                        userVisibleOnly: true,
                        applicationServerKey: urlBase64ToUint8Array(vapidPublicKey)
                    });
                }
                return JSON.stringify({
                    endpoint: sub.endpoint,
                    p256dh: arrayBufferToBase64Url(sub.getKey('p256dh')),
                    auth: arrayBufferToBase64Url(sub.getKey('auth'))
                });
            } catch {
                return null;
            }
        },

        unsubscribePush: async function () {
            try {
                if (!('serviceWorker' in navigator)) return;
                const reg = await navigator.serviceWorker.getRegistration();
                if (!reg || !reg.pushManager) return;
                const sub = await reg.pushManager.getSubscription();
                if (sub) await sub.unsubscribe();
            } catch { }
        },

        getLocalTimezone: function () {
            try {
                return Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
            } catch {
                return 'UTC';
            }
        }
    };
})();
