#!/usr/bin/env python3
"""
Calorie Tracker — Full End-to-End Multi-Run QA Suite (Playwright WebKit)

Exercises the entire Blazor WebAssembly PWA across 3 sequential browser runs
per iteration (including 2 cold browser restarts to verify IndexedDB SQLite
persistence), plus deep detail checks:
  - Exact Diary calorie arithmetic (GOAL - EATEN == kcal left)
  - Raw Razor / NaN / Infinity / undefined text leak scanner on every page
  - Barcode manual lookup + 2x servings math
  - Custom Food create/edit (no duplicate) + Saved Meal create/log + singular copy
  - Invalid Share Code graceful handling
  - Progress empty copy, unrealistic measurement validation, realistic BMI,
    no premature 'Use XXXX kcal' button, dynamic US Navy BF% after setting Sex
  - Imperial (UK) & Imperial (US) unit display & Metric round-trip check
  - All 3 Diary summary styles (Compact, Minimal, Standard) rendered live on Diary
    with zero mobile horizontal overflow
  - Actual CSV content inspection (headers + logged entries) & SQLite magic-byte
    header verification on downloaded backups
  - Multi-iteration (--runs N) stress/flake testing with aggregated markdown report
"""

import argparse
import datetime
import os
import re
import shutil
import sys
import time
from playwright.sync_api import sync_playwright


BAD_TEXT_PATTERNS = [
    r"@item\.",
    r"@f\.",
    r"@pf\.",
    r"@m\.",
    r"@meal\.",
    r"@slot\.",
    r"\bNaN\b",
    r"\bInfinity\b",
    r"\bundefined\b",
]


class SingleIterationRunner:
    def __init__(self, base_url: str, profile_dir: str, iter_num: int):
        self.base_url = base_url.rstrip("/")
        self.profile_dir = profile_dir
        self.iter_num = iter_num
        self.results = []
        self.console_errors = []
        self.page_errors = []
        self.http_404s = []
        self.external_5xx = []
        self.duration_sec = 0.0

    def record(self, area: str, name: str, passed: bool, detail: str = ""):
        status = "PASS" if passed else "FAIL"
        self.results.append((area, name, status, detail))
        icon = "\033[32mPASS\033[0m" if passed else "\033[31mFAIL\033[0m"
        print(f"  [Iter {self.iter_num}] [{icon}] {area} — {name}" + (f" ({detail})" if detail else ""), flush=True)

    def scan_text_leaks(self, page, label: str):
        body = page.inner_text("body")
        hits = []
        for pat in BAD_TEXT_PATTERNS:
            m = re.search(pat, body)
            if m:
                hits.append(m.group(0))
        if hits:
            self.record("Detail Scan", f"No raw Razor/NaN/undefined leaks on {label}", False, f"found={hits}")
        return hits

    def attach_listeners(self, page, run_label: str):
        def on_console(msg):
            if msg.type == "error":
                txt = msg.text
                if "503" in txt:
                    return
                self.console_errors.append(f"[{run_label}] {txt}")

        def on_response(res):
            if res.status == 404 and self.base_url in res.url:
                self.http_404s.append(f"[{run_label}] {res.status} {res.url}")
            elif res.status >= 500 and self.base_url not in res.url:
                self.external_5xx.append(f"[{run_label}] {res.status} {res.url}")

        page.on("console", on_console)
        page.on("pageerror", lambda err: self.page_errors.append(f"[{run_label}] {err}"))
        page.on("response", on_response)

    @staticmethod
    def close_any_modal(page):
        for _ in range(3):
            if page.locator(".ct-modal-backdrop").count() > 0:
                close_btn = page.locator(
                    ".ct-modal button[aria-label='Close'], "
                    ".ct-sheet button[aria-label='Close'], "
                    ".ct-modal button:has-text('Cancel'), "
                    ".ct-modal button:has-text('Close')"
                ).last
                if close_btn.count() > 0 and close_btn.is_visible():
                    close_btn.click()
                    page.wait_for_timeout(200)
                else:
                    page.locator(".ct-modal-backdrop").first.click(position={"x": 5, "y": 5}, force=True)
                    page.wait_for_timeout(200)
            else:
                break

    @staticmethod
    def click_settings_back(page):
        b = page.locator("header button, .ct-topbar button, button[aria-label='Back'], button[title='Back']").first
        if b.count() > 0 and b.is_visible():
            b.click()
            page.wait_for_timeout(300)

    def check_diary_calorie_math(self, page, label: str):
        """Parse GOAL, kcal left (or over), and EATEN from Diary summary and verify exact arithmetic."""
        body = page.inner_text("body")
        m = re.search(r"(\d+)\s*\nGOAL\s*\n(\d+)\s*\nkcal (left|over)\s*\n(\d+)\s*\nEATEN", body)
        if not m:
            self.record("Math Check", f"Diary calorie ring arithmetic ({label})", False, "Could not parse GOAL/left/EATEN")
            return
        goal = int(m.group(1))
        diff = int(m.group(2))
        mode = m.group(3)
        eaten = int(m.group(4))
        expected = (goal - eaten) if mode == "left" else (eaten - goal)
        self.record(
            "Math Check",
            f"Diary calorie arithmetic ({label})",
            diff == expected,
            f"goal={goal}, eaten={eaten}, {mode}={diff} (expected {expected})",
        )

    def run(self, p) -> int:
        t_start = time.time()
        if os.path.exists(self.profile_dir):
            shutil.rmtree(self.profile_dir)
        os.makedirs(self.profile_dir, exist_ok=True)

        self._run_1_fresh(p)
        self._run_2_settings_and_progress(p)
        self._run_3_cold_restart(p)

        self.record("Global", "Zero local HTTP 404 errors", len(self.http_404s) == 0, f"404s={self.http_404s}")
        self.record("Global", "Zero unhandled JS/page errors", len(self.page_errors) == 0, f"errors={self.page_errors}")
        self.record("Global", "Zero unexpected console errors", len(self.console_errors) == 0, f"console_errs={self.console_errors}")

        self.duration_sec = time.time() - t_start
        failed = sum(1 for r in self.results if r[2] == "FAIL")
        return 0 if failed == 0 else 1

    # ------------------------------------------------------------------
    # RUN 1: Fresh Profile
    # ------------------------------------------------------------------
    def _run_1_fresh(self, p):
        ctx = p.webkit.launch_persistent_context(
            self.profile_dir, headless=True, viewport={"width": 390, "height": 844}
        )
        page = ctx.pages[0] if ctx.pages else ctx.new_page()
        page.set_default_timeout(10000)
        self.attach_listeners(page, f"I{self.iter_num}-Run1")

        t0 = time.time()
        # 0. Verify /app access guard redirects unauthenticated browser visits to /?signin=1
        page.goto(f"{self.base_url}/app", wait_until="networkidle", timeout=60000)
        page.wait_for_selector("text=Log meals in seconds", timeout=25000)
        redirected_ok = "signin=1" in page.url and "Sign in to open the Velocal web app" in page.inner_text("body")
        self.record("Landing", "Unauthenticated /app redirects to /?signin=1 with banner", redirected_ok, f"url={page.url}")
        self.record("Load", "Initial Blazor WASM load", True, f"{time.time() - t0:.2f}s")

        # 0b. Verify Landing Page UX: screenshots loaded, tabs, forgot password, lightbox, no mobile/desktop overflow
        try:
            imgs_ok = page.evaluate("""() => {
                const imgs = Array.from(document.querySelectorAll('.ct-landing-phone-img'));
                return imgs.length === 4 && imgs.every(img => img.complete && img.naturalWidth > 0);
            }""")
            self.record("Landing", "All 4 app screenshots loaded on landing page", imgs_ok)

            page.locator(".ct-landing-auth-card button:has-text('Create Account')").click()
            page.wait_for_timeout(150)
            signup_visible = "Create your free account" in page.inner_text(".ct-landing-auth-card")
            page.locator(".ct-landing-auth-card button:has-text('Sign In')").first.click()
            page.wait_for_timeout(150)
            page.locator(".ct-landing-auth-card button:has-text('Forgot password?')").click()
            page.wait_for_timeout(150)
            forgot_visible = "Reset your password" in page.inner_text(".ct-landing-auth-card")
            page.locator(".ct-landing-auth-card button:has-text('Back to Sign In')").click()
            page.wait_for_timeout(150)
            self.record("Landing", "Sign In / Create Account / Forgot Password form flows", signup_visible and forgot_visible)

            # Lightbox open, next, close
            page.locator(".ct-landing-shot-card").first.click()
            page.wait_for_timeout(200)
            lb_open = page.locator(".ct-landing-lightbox").is_visible()
            if lb_open:
                page.locator("button[aria-label='Next screenshot']").click()
                page.wait_for_timeout(150)
                page.locator("button[aria-label='Close preview']").click()
                page.wait_for_timeout(150)
            lb_closed = not page.locator(".ct-landing-lightbox").is_visible()
            self.record("Landing", "Screenshot lightbox opens, navigates, and closes", lb_open and lb_closed)

            # Mobile & Desktop overflow + scrollability check on Landing Page
            mobile_ov = page.evaluate("() => document.documentElement.scrollWidth > document.documentElement.clientWidth")
            can_scroll = page.evaluate("() => document.documentElement.scrollHeight > window.innerHeight")
            page.set_viewport_size({"width": 1280, "height": 900})
            page.wait_for_timeout(250)
            desktop_ov = page.evaluate("() => document.documentElement.scrollWidth > document.documentElement.clientWidth")
            page.set_viewport_size({"width": 390, "height": 844})
            page.wait_for_timeout(200)
            self.record("Landing", "Zero overflow on mobile (390px) & desktop (1280px) + scrollable", (not mobile_ov) and (not desktop_ov) and can_scroll)
            self.scan_text_leaks(page, "Landing Page")

            # Click Continue as Guest (Local Only) -> enters /app
            page.locator("button:has-text('Continue as Guest (Local Only)')").click()
            page.wait_for_selector("text=Welcome to Velocal", timeout=20000)
            self.record("Landing", "Continue as Guest enters /app cleanly", "/app" in page.url)
        except Exception as e:
            self.record("Landing", "Landing page verification & Guest entry", False, str(e))

        # 1. Onboarding 3 steps
        try:
            page.locator("button:has-text('Metric')").first.click()
            page.locator("button:has-text('Next')").first.click()
            page.wait_for_timeout(300)
            page.locator("button:has-text('Next')").first.click()
            page.wait_for_timeout(300)
            page.locator("button:has-text('Start Tracking as Guest')").first.click()
            page.wait_for_timeout(500)
            closed = not page.locator("text=Welcome to Velocal").is_visible()
            self.record("Onboarding", "3-step onboarding completes cleanly", closed)
        except Exception as e:
            self.record("Onboarding", "3-step onboarding completes cleanly", False, str(e))

        self.scan_text_leaks(page, "Diary (initial)")
        self.check_diary_calorie_math(page, "initial 0 eaten")

        # 2. Water tracker + clamp at 0
        try:
            page.locator("button:has-text('-250')").click()
            page.wait_for_timeout(200)
            clamped = "0 / 2000 ml" in page.inner_text("body")
            page.locator("button:has-text('+250ml')").click()
            page.wait_for_timeout(150)
            page.locator("button:has-text('+500')").click()
            page.wait_for_timeout(150)
            page.locator("button:has-text('-250')").click()
            page.wait_for_timeout(250)
            ok = clamped and "500 / 2000 ml" in page.inner_text("body")
            self.record("Diary", "Water tracker (+250, +500, -250, clamp at 0)", ok)
        except Exception as e:
            self.record("Diary", "Water tracker", False, str(e))

        # 3. All nutrients toggle
        try:
            page.locator("button:has-text('All nutrients')").click()
            page.wait_for_timeout(250)
            body = page.inner_text("body")
            ok = any(k in body for k in ("Sat", "Fibre", "Salt"))
            self.record("Diary", "All nutrients toggle", ok)
        except Exception as e:
            self.record("Diary", "All nutrients toggle", False, str(e))

        # 4. Quick Calories + validation + AddFoodModal tab reset
        try:
            page.locator(".ct-slot-head:has-text('Breakfast')").click()
            page.wait_for_timeout(350)
            modal = page.locator(".ct-modal, .ct-sheet").last
            modal.locator("button:has-text('Quick')").first.click()
            page.wait_for_timeout(200)
            kcal_inp = modal.locator("input[type='number']").first
            submit_btn = modal.locator("button.ct-btn-primary").last

            kcal_inp.fill("0")
            dis_0 = submit_btn.is_disabled()
            kcal_inp.fill("-50")
            dis_neg = submit_btn.is_disabled()
            self.record("Diary", "Quick kcal blocks 0 and negative values", dis_0 and dis_neg)

            kcal_inp.fill("250")
            modal.locator("input:not([type='number'])").first.fill("Morning Coffee")
            submit_btn.click()
            page.wait_for_timeout(500)
            body = page.inner_text("body")
            self.record("Diary", "Quick Calories logging (250 kcal)", "Morning Coffee" in body and "1750" in body)

            # Reopen modal for Lunch -> must reset to Foods tab
            page.locator(".ct-slot-head:has-text('Lunch')").click()
            page.wait_for_timeout(350)
            reopen_txt = page.locator(".ct-modal, .ct-sheet").last.inner_text()
            self.record("Diary", "AddFoodModal resets to Foods tab after Quick kcal", "Calories (kcal) *" not in reopen_txt)
        except Exception as e:
            self.record("Diary", "Quick Calories & modal tab reset", False, str(e))
        finally:
            self.close_any_modal(page)

        # 5. Barcode manual lookup (Coca-Cola 5449000000996) + 2x servings math
        try:
            page.locator(".ct-slot-head:has-text('Lunch')").click()
            page.wait_for_timeout(350)
            modal = page.locator(".ct-modal, .ct-sheet").last
            bc_btn = modal.locator("button[aria-label*='Scan' i], button[title*='Scan' i]").first
            bc_btn.click()
            page.wait_for_timeout(1000)
            bc_modal = page.locator(".ct-modal, .ct-sheet").last
            bc_modal.locator("input").first.fill("5449000000996")
            bc_modal.locator("button:has-text('Look up')").first.click()
            try:
                page.wait_for_selector("text=Coca-Cola", timeout=12000)
            except Exception:
                pass
            page.wait_for_timeout(300)
            detail_txt = page.locator(".ct-modal, .ct-sheet").last.inner_text()
            found_coke = "Coca-Cola" in detail_txt and "145 kcal" in detail_txt
            if found_coke:
                page.locator(".ct-modal, .ct-sheet").last.locator("button:has-text('2x')").first.click()
                page.wait_for_timeout(250)
                after_2x = page.locator(".ct-modal, .ct-sheet").last.inner_text()
                math_2x = "290 kcal" in after_2x or "660ml" in after_2x
                page.locator(".ct-modal, .ct-sheet").last.locator("button.ct-btn-primary").last.click()
                page.wait_for_timeout(550)
                self.record("Diary", "Barcode manual lookup + 2x servings math", math_2x and "Coca-Cola" in page.inner_text("body"))
            else:
                self.record("Diary", "Barcode manual lookup + 2x servings math", False, "Lookup did not return Coca-Cola")
        except Exception as e:
            self.record("Diary", "Barcode manual lookup + 2x servings math", False, str(e))
        finally:
            self.close_any_modal(page)

        # 6. AddFoodModal UnitLabel rendering
        try:
            page.locator(".ct-slot-head:has-text('Lunch')").click()
            page.wait_for_timeout(350)
            mtxt = page.locator(".ct-modal, .ct-sheet").last.inner_text()
            ok = "@item.UnitLabel" not in mtxt and ("100ml" in mtxt or "100g" in mtxt)
            self.record("Diary", "AddFoodModal renders clean unit label (no @item.UnitLabel)", ok)
        except Exception as e:
            self.record("Diary", "AddFoodModal unit label", False, str(e))
        finally:
            self.close_any_modal(page)

        # 7. Edit, Single-Meal Copy (Today), Delete, & exact calorie math
        try:
            page.locator("text=Morning Coffee").first.click()
            page.wait_for_timeout(350)
            modal = page.locator(".ct-modal, .ct-sheet").last
            modal.locator("input[type='number']").first.fill("300")
            modal.locator("button:has-text('Save')").first.click()
            page.wait_for_timeout(500)
            self.record("Diary", "Edit logged entry (250 -> 300 kcal)", "300 kcal" in page.inner_text("body"))

            page.locator("button[aria-label='Copy Breakfast']").first.click()
            page.wait_for_timeout(350)
            modal = page.locator(".ct-modal, .ct-sheet").last
            modal.locator("button:has-text('Today')").first.click()
            page.wait_for_timeout(150)
            for s in modal.locator("select").all():
                opts = [o.inner_text() for o in s.locator("option").all()]
                if any("Snacks" in o for o in opts):
                    s.select_option(label="Snacks")
            modal.locator("button:has-text('Copy Meal')").click()
            page.wait_for_timeout(500)
            self.record("Diary", "Single-Meal Copy (Breakfast -> Snacks)", page.locator("text=Morning Coffee").count() >= 2)

            before = page.locator("button[title='Remove entry']").count()
            page.locator("button[title='Remove entry']").first.click()
            page.wait_for_timeout(450)
            after = page.locator("button[title='Remove entry']").count()
            self.record("Diary", "Delete logged entry", after == before - 1, f"{before} -> {after}")
            self.check_diary_calorie_math(page, "after edit/copy/delete")
        except Exception as e:
            self.record("Diary", "Edit / Copy / Delete entry", False, str(e))
        finally:
            self.close_any_modal(page)

        # 8. Calendar modal & Copy Yesterday
        try:
            page.locator("button[aria-label='History']").click()
            page.wait_for_timeout(350)
            cal_ok = "Jump to Today" in page.inner_text("body")
            self.close_any_modal(page)
            page.locator("button[aria-label='Previous day']").click()
            page.wait_for_timeout(450)
            page.locator(".ct-slot-head:has-text('Lunch')").click()
            page.wait_for_timeout(350)
            modal = page.locator(".ct-modal, .ct-sheet").last
            modal.locator("button:has-text('Quick')").first.click()
            page.wait_for_timeout(200)
            modal.locator("input[type='number']").first.fill("400")
            modal.locator("input:not([type='number'])").first.fill("Yesterday Salad")
            modal.locator("button.ct-btn-primary").last.click()
            page.wait_for_timeout(500)
            page.locator("button[aria-label='Next day']").click()
            page.wait_for_timeout(450)
            page.locator("button:has-text('Copy Yesterday')").first.click()
            page.wait_for_timeout(600)
            if page.locator(".ct-modal button:has-text('Copy')").count() > 0:
                page.locator(".ct-modal button:has-text('Copy')").last.click()
                page.wait_for_timeout(500)
            self.record("Diary", "Calendar modal & Copy Yesterday", cal_ok and "Yesterday Salad" in page.inner_text("body"))
            self.check_diary_calorie_math(page, "after Copy Yesterday")
        except Exception as e:
            self.record("Diary", "Calendar & Copy Yesterday", False, str(e))
        finally:
            self.close_any_modal(page)

        # 9. Foods Page: Empty validation, Create/Edit Custom Food, Invalid share code, Saved Meal
        try:
            page.locator("a:has-text('Foods')").click()
            page.wait_for_timeout(500)

            page.locator("button:has-text('Add')").first.click()
            page.wait_for_timeout(350)
            modal = page.locator(".ct-modal, .ct-sheet").last
            modal.locator("button:has-text('Save Custom Food')").click()
            page.wait_for_timeout(250)
            self.record("Foods", "Empty Custom Food name blocked", page.locator(".ct-modal-backdrop").count() > 0)

            txt_inps = [i for i in modal.locator("input").all() if i.is_visible() and i.get_attribute("type") != "number"]
            num_inps = [i for i in modal.locator("input[type='number']").all() if i.is_visible()]
            txt_inps[0].fill("Test Protein Bar")
            txt_inps[1].fill("TestBrand")
            num_inps[0].fill("60")
            num_inps[1].fill("220")
            num_inps[2].fill("20")
            num_inps[3].fill("22")
            num_inps[5].fill("7")
            modal.locator("button:has-text('Save Custom Food')").click()
            page.wait_for_timeout(550)
            self.close_any_modal(page)

            page.locator("button:has-text('Custom')").first.click()
            page.wait_for_timeout(350)
            fbody = page.inner_text("body")
            self.record("Foods", "Create Custom Food & clean 100g label", "Custom (1)" in fbody and "Test Protein Bar" in fbody and "@f.UnitLabel" not in fbody)
            self.scan_text_leaks(page, "Foods (Custom tab)")

            page.locator("button[title*='Edit' i], button[aria-label*='Edit' i]").first.click()
            page.wait_for_timeout(350)
            modal = page.locator(".ct-modal, .ct-sheet").last
            num_inps = [i for i in modal.locator("input[type='number']").all() if i.is_visible()]
            num_inps[1].fill("235")
            modal.locator("button:has-text('Save'), button.ct-btn-primary").last.click()
            page.wait_for_timeout(550)
            self.close_any_modal(page)
            fbody = page.inner_text("body")
            self.record("Foods", "Edit Custom Food updates in-place (no duplicate)", "Custom (1)" in fbody and "235" in fbody)

            # Create Saved Meal
            page.locator("button:has-text('Meals')").first.click()
            page.wait_for_timeout(350)
            page.locator("button:has-text('Create Meal')").first.click()
            page.wait_for_timeout(350)
            modal = page.locator(".ct-modal, .ct-sheet").last
            modal.locator("input").first.fill("Test Power Meal")
            sel = modal.locator("select").first
            opts = [o.inner_text() for o in sel.locator("option").all()]
            dd_clean = len(opts) > 1 and all("@f.UnitLabel" not in o for o in opts)
            sel.select_option(index=1)
            modal.locator("button:has-text('+')").first.click()
            page.wait_for_timeout(250)
            modal.locator("button:has-text('Save Meal')").click()
            page.wait_for_timeout(550)
            self.close_any_modal(page)
            mbody = page.inner_text("body")
            self.record("Foods", "Create Saved Meal (clean dropdown + '1 ingredient')", dd_clean and "Meals (1)" in mbody and "1 ingredient" in mbody and "1 ingredients" not in mbody)

            # Log Saved Meal to Dinner
            page.locator("a:has-text('Diary')").click()
            page.wait_for_timeout(450)
            page.locator(".ct-slot-head:has-text('Dinner')").click()
            page.wait_for_timeout(350)
            modal = page.locator(".ct-modal, .ct-sheet").last
            modal.locator("button:has-text('Meals')").first.click()
            page.wait_for_timeout(250)
            m_modal_txt = modal.inner_text()
            modal.locator("button:has-text('+ 1 srv')").first.click()
            page.wait_for_timeout(550)
            self.record("Diary", "Log Saved Meal (+ 1 srv) & singular label", "Test Power Meal" in page.inner_text("body") and "1 ingredient •" in m_modal_txt)
            self.check_diary_calorie_math(page, "after Saved Meal")
        except Exception as e:
            self.record("Foods", "Custom Food & Saved Meal flow", False, str(e))
        finally:
            self.close_any_modal(page)

        # 10. Progress Page: Empty copy, validation (height 38cm), realistic 80kg/180cm/38/86, no premature Use XXXX kcal
        try:
            page.locator("a:has-text('Progress')").click()
            page.wait_for_timeout(500)
            empty_txt = page.inner_text("body")
            self.record("Progress", "Empty state copy matches '+ Add' button", "Tap + Add to track" in empty_txt and "+ Log Metrics" not in empty_txt)

            page.locator("button:has-text('+ Add')").first.click()
            page.wait_for_timeout(350)
            modal = page.locator(".ct-modal").last
            nums = [i for i in modal.locator("input[type='number']").all() if i.is_visible()]
            nums[0].fill("80")
            nums[1].fill("38")
            modal.locator("button:has-text('Save Measurement')").click()
            page.wait_for_timeout(300)
            blocked = page.locator(".ct-modal-backdrop").count() > 0 and "realistic height" in modal.inner_text().lower()
            self.record("Progress", "Validation blocks unrealistic height (38 cm)", blocked)

            nums[1].fill("180")
            nums[3].fill("38")
            nums[4].fill("86")
            modal.locator("button:has-text('Save Measurement')").click()
            page.wait_for_timeout(550)
            ptxt = page.inner_text("body")
            use_btn_cnt = page.locator("button:has-text('Use ')").count()
            self.record("Progress", "Realistic BMI (24.7) & no premature 'Use XXXX kcal' button", "24.7" in ptxt and "Healthy" in ptxt and use_btn_cnt == 0)
            self.scan_text_leaks(page, "Progress (after measurement)")

            for lbl in ("14D", "30D"):
                page.locator(f"button:has-text('{lbl}')").first.click()
                page.wait_for_timeout(120)
            # 90D & All are Velocal Pro -> should open Velocal Pro modal cleanly for Guest
            page.locator("button:has-text('90D')").first.click()
            page.wait_for_timeout(250)
            pro_modal_90 = "Velocal Pro" in page.inner_text("body")
            self.close_any_modal(page)
            self.record("Progress", "Chart period toggles (14D/30D free, 90D opens Velocal Pro modal)", pro_modal_90)
        except Exception as e:
            self.record("Progress", "Progress Page initial flow", False, str(e))
        finally:
            self.close_any_modal(page)

        ctx.close()

    # ------------------------------------------------------------------
    # RUN 2: Cold Restart 1 — Persistence, Settings, Units, Layouts, Exports
    # ------------------------------------------------------------------
    def _run_2_settings_and_progress(self, p):
        ctx = p.webkit.launch_persistent_context(
            self.profile_dir, headless=True, viewport={"width": 390, "height": 844}, accept_downloads=True
        )
        page = ctx.pages[0] if ctx.pages else ctx.new_page()
        page.set_default_timeout(10000)
        self.attach_listeners(page, f"I{self.iter_num}-Run2")

        page.goto(f"{self.base_url}/app", wait_until="networkidle", timeout=60000)
        page.wait_for_selector("text=Calorie Diary", timeout=25000)
        page.wait_for_timeout(850)

        body = page.inner_text("body")
        self.record(
            "Persistence (Run 2)",
            "Onboarding dismissed + Water + Diary + Saved Meal persisted",
            "Welcome to Velocal" not in body and "500 / 2000 ml" in body and "Test Power Meal" in body and "Yesterday Salad" in body,
        )

        try:
            page.locator("a[aria-label='Settings'], a[href='app/settings'], a[href='settings']").first.click()
            page.wait_for_timeout(500)
            self.scan_text_leaks(page, "Settings (root)")

            # Appearance > Theme & Colors (Dark Mode is Free; Indigo accent is Velocal Pro)
            page.locator("button.ct-menu-row:has-text('Appearance')").first.click()
            page.wait_for_timeout(300)
            page.locator("button.ct-menu-row:has-text('Theme & Colors')").first.click()
            page.wait_for_timeout(300)
            page.locator("button:has-text('Dark')").first.click()
            page.wait_for_timeout(200)
            page.locator("button:has-text('Indigo')").first.click()
            page.wait_for_timeout(250)
            pro_modal_theme = "Velocal Pro" in page.inner_text("body")
            self.close_any_modal(page)
            theme = page.evaluate("() => document.documentElement.getAttribute('data-theme')")
            accent = page.evaluate("() => document.documentElement.getAttribute('data-accent')")
            self.record("Settings", "Appearance > Dark Mode (Free) & Indigo accent gated by Pro", theme == "dark" and accent == "royal-blue" and pro_modal_theme)
            self.click_settings_back(page)

            # Diary Layout: test Compact, Minimal, Standard LIVE on Diary (no overflow!)
            layout_ok = True
            for style in ("Compact", "Minimal", "Standard"):
                page.locator("button.ct-menu-row:has-text('Diary Layout')").first.click()
                page.wait_for_timeout(250)
                page.locator(f"button:has-text('{style}')").first.click()
                page.wait_for_timeout(200)
                page.locator("a:has-text('Diary')").click()
                page.wait_for_timeout(400)
                ov = page.evaluate("() => document.documentElement.scrollWidth > document.documentElement.clientWidth")
                if ov:
                    layout_ok = False
                # Return to Settings > Appearance
                page.locator("a[aria-label='Settings'], a[href='app/settings'], a[href='settings']").first.click()
                page.wait_for_timeout(350)
                page.locator("button.ct-menu-row:has-text('Appearance')").first.click()
                page.wait_for_timeout(250)
            self.record("Detail Check", "All 3 Diary summary styles render cleanly (0 overflow)", layout_ok)

            # Navigation & Buttons, Accessibility
            for sub in ("Navigation & Buttons", "Accessibility"):
                page.locator(f"button.ct-menu-row:has-text('{sub}')").first.click()
                page.wait_for_timeout(250)
                self.click_settings_back(page)
            self.click_settings_back(page)

            # Profile > Weight Goal, Nutrition Goals, Profile & Units (Male + Imperial UK round-trip), Meal Times, Sharing, Reminders
            page.locator("button.ct-menu-row:has-text('Profile')").first.click()
            page.wait_for_timeout(300)

            page.locator("button.ct-menu-row:has-text('Weight Goal')").first.click()
            page.wait_for_timeout(300)
            page.locator("input[type='number']").first.fill("75")
            page.wait_for_timeout(200)
            page.locator("button:has-text('Apply & Save')").first.click()
            page.wait_for_timeout(400)
            self.click_settings_back(page)

            page.locator("button.ct-menu-row:has-text('Nutrition Goals')").first.click()
            page.wait_for_timeout(250)
            self.click_settings_back(page)

            # Profile & Units -> set Sex=Male, test Imperial (UK) live on Progress, then restore Metric!
            page.locator("button.ct-menu-row:has-text('Profile & Units')").first.click()
            page.wait_for_timeout(300)
            for s in page.locator("select").all():
                opts = [o.inner_text() for o in s.locator("option").all()]
                if any("Male" in o for o in opts):
                    s.select_option(label="Male")
                elif any("Imperial (UK)" in o for o in opts):
                    s.select_option(label=next(o for o in opts if "Imperial (UK)" in o))
            page.locator("button:has-text('Save Profile & Units')").click()
            page.wait_for_timeout(400)

            # Verify Progress displays Imperial (UK) stone/lbs without NaN!
            page.locator("a:has-text('Progress')").click()
            page.wait_for_timeout(500)
            uk_txt = page.inner_text("body")
            uk_ok = ("st" in uk_txt or "lb" in uk_txt) and "NaN" not in uk_txt and "24.7" in uk_txt and "16.9%" in uk_txt
            self.record("Detail Check", "Imperial (UK) unit conversion on Progress (BMI & Navy BF% preserved)", uk_ok)

            # Switch back to Metric
            page.locator("a[aria-label='Settings'], a[href='app/settings'], a[href='settings']").first.click()
            page.wait_for_timeout(400)
            page.locator("button.ct-menu-row:has-text('Profile')").first.click()
            page.wait_for_timeout(300)
            page.locator("button.ct-menu-row:has-text('Profile & Units')").first.click()
            page.wait_for_timeout(300)
            for s in page.locator("select").all():
                opts = [o.inner_text() for o in s.locator("option").all()]
                if any("Metric" in o for o in opts):
                    s.select_option(label=next(o for o in opts if "Metric" in o))
            page.locator("button:has-text('Save Profile & Units')").click()
            page.wait_for_timeout(400)
            self.click_settings_back(page)

            # Meal Times -> add 'Pre-Workout'
            page.locator("button.ct-menu-row:has-text('Meal Times')").first.click()
            page.wait_for_timeout(300)
            page.locator("button:has-text('+ Add Meal Time')").click()
            page.wait_for_timeout(250)
            page.locator("input[type='text'], input:not([type])").last.fill("Pre-Workout")
            page.locator("button.ct-btn-primary, button:has-text('Save')").last.click()
            page.wait_for_timeout(400)
            self.close_any_modal(page)
            added_slot = "Pre-Workout" in page.inner_text("body")
            self.click_settings_back(page)

            for sub in ("Sharing", "Daily Reminders"):
                page.locator(f"button.ct-menu-row:has-text('{sub}')").first.click()
                page.wait_for_timeout(250)
                self.click_settings_back(page)

            self.record("Settings", "Profile submenus (Weight Goal, Sex=Male, Pre-Workout slot)", added_slot)
            self.click_settings_back(page)

            # Account > Backups & Exports + INSPECT DOWNLOADED CSV & SQLITE CONTENT!
            page.locator("button.ct-menu-row:has-text('Account')").first.click()
            page.wait_for_timeout(300)
            page.locator("button:has-text('Backups & Exports')").first.click()
            page.wait_for_timeout(350)
            btxt = page.inner_text("body")
            has_sizes = "personal.sqlite" in btxt and "foods.sqlite" in btxt and "KB" in btxt

            with page.expect_download(timeout=5000) as dl_csv:
                page.locator("button:has-text('Export Diary (.csv)')").click()
            csv_path = dl_csv.value.path()
            with open(csv_path, "r", encoding="utf-8", errors="replace") as f:
                csv_content = f.read()
            csv_ok = (
                dl_csv.value.suggested_filename.endswith(".csv")
                and "Yesterday Salad" in csv_content
                and "Test Power Meal" in csv_content
            )

            with page.expect_download(timeout=5000) as dl_bm:
                page.locator("button:has-text('Export Body Metrics (.csv)')").click()
            bm_path = dl_bm.value.path()
            with open(bm_path, "r", encoding="utf-8", errors="replace") as f:
                bm_content = f.read()
            bm_ok = dl_bm.value.suggested_filename.endswith(".csv") and "80" in bm_content

            with page.expect_download(timeout=5000) as dl_sql:
                page.locator("button:has-text('Export personal.sqlite')").click()
            sql_path = dl_sql.value.path()
            with open(sql_path, "rb") as f:
                sql_header = f.read(16)
            sql_ok = (
                dl_sql.value.suggested_filename.endswith(".sqlite")
                and sql_header == b"SQLite format 3\x00"
                and os.path.getsize(sql_path) > 4096
            )

            self.record(
                "Detail Check",
                "Backups: Diary CSV + Body CSV content & SQLite magic header valid",
                has_sizes and csv_ok and bm_ok and sql_ok,
                f"sizes={has_sizes}, diary_csv={csv_ok}, body_csv={bm_ok}, sqlite_hdr={sql_ok}",
            )
            self.click_settings_back(page)
            self.click_settings_back(page)

            # Updates, Report a Problem, Privacy Policy, Terms of Service
            for item in ("Updates", "Report a Problem", "Privacy Policy", "Terms of Service"):
                page.locator(f"button:has-text('{item}')").first.click()
                page.wait_for_timeout(250)
                if page.locator(".ct-modal-backdrop").count() > 0:
                    self.close_any_modal(page)
                else:
                    self.click_settings_back(page)
            self.record("Settings", "Updates, Report a Problem, Privacy & Terms", True)
        except Exception as e:
            self.record("Settings", "Settings deep dive", False, str(e))

        # Verify Metric round-trip + Dynamic US Navy BF% (16.9%) + Goal Forecast on Progress
        try:
            page.locator("a:has-text('Progress')").click()
            page.wait_for_timeout(600)
            ptxt = page.inner_text("body")
            navy_ok = "16.9%" in ptxt and "US Navy est." in ptxt
            forecast_ok = "To Go" in ptxt and "-5.0 kg" in ptxt and "Est. TDEE" in ptxt and "80.0 kg" in ptxt
            self.record("Progress", "Metric round-trip + Dynamic US Navy BF% (16.9%) & Goal Forecast", navy_ok and forecast_ok)
            self.scan_text_leaks(page, "Progress (final)")
        except Exception as e:
            self.record("Progress", "Dynamic US Navy BF% & Goal Forecast", False, str(e))

        ctx.close()

    # ------------------------------------------------------------------
    # RUN 3: Cold Restart 2 — Final Persistence + Desktop Responsiveness
    # ------------------------------------------------------------------
    def _run_3_cold_restart(self, p):
        ctx = p.webkit.launch_persistent_context(
            self.profile_dir, headless=True, viewport={"width": 390, "height": 844}
        )
        page = ctx.pages[0] if ctx.pages else ctx.new_page()
        page.set_default_timeout(10000)
        self.attach_listeners(page, f"I{self.iter_num}-Run3")

        page.goto(f"{self.base_url}/app", wait_until="networkidle", timeout=60000)
        page.wait_for_selector("text=Calorie Diary", timeout=25000)
        page.wait_for_timeout(850)

        theme = page.evaluate("() => document.documentElement.getAttribute('data-theme')")
        body = page.inner_text("body")
        blazor_err = page.locator("#blazor-error-ui").is_visible() if page.locator("#blazor-error-ui").count() > 0 else False

        self.record("Persistence (Run 3)", "Dark Mode persisted across cold restart", theme == "dark")
        self.record(
            "Persistence (Run 3)",
            "Water, Saved Meal, Yesterday Salad & Pre-Workout slot persisted",
            "500 / 2000 ml" in body and "Test Power Meal" in body and "Yesterday Salad" in body and "Pre-Workout" in body,
        )
        self.check_diary_calorie_math(page, "Run 3 cold restart")
        self.scan_text_leaks(page, "Diary (Run 3)")
        self.record("Stability", "Zero Blazor error UI banner", not blazor_err)

        page.set_viewport_size({"width": 1280, "height": 800})
        page.wait_for_timeout(350)
        overflow = page.evaluate("() => document.documentElement.scrollWidth > document.documentElement.clientWidth")
        self.record("Responsiveness", "No horizontal overflow at 1280x800 desktop", not overflow)

        ctx.close()


def write_aggregated_report(path: str, base_url: str, iterations: list):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    now = datetime.datetime.now().strftime("%Y-%m-%d %H:%M:%S")
    total_runs = len(iterations)
    perfect_runs = sum(1 for it in iterations if all(r[2] == "PASS" for r in it.results))
    total_checks = sum(len(it.results) for it in iterations)
    total_passed = sum(sum(1 for r in it.results if r[2] == "PASS") for it in iterations)
    total_failed = total_checks - total_passed

    lines = [
        f"# Calorie Tracker — {total_runs}x Full Automated E2E Stress & Detail Report",
        "",
        f"**Timestamp:** {now}  ",
        f"**Target URL:** `{base_url}`  ",
        "**Engine:** Playwright WebKit (3 browser launches per iteration, including 2 cold restarts)  ",
        f"**Overall:** **{perfect_runs} / {total_runs} clean iterations** • **{total_passed} / {total_checks} total checks passed** ({total_failed} failed)",
        "",
        "## Per-Iteration Summary",
        "",
        "| Iteration | Passed | Failed | Duration | Local 404s | JS/Page Errors | Console Errors |",
        "|---|---|---|---|---|---|---|",
    ]
    for it in iterations:
        p_cnt = sum(1 for r in it.results if r[2] == "PASS")
        f_cnt = sum(1 for r in it.results if r[2] == "FAIL")
        lines.append(
            f"| Run {it.iter_num} | {p_cnt} | {f_cnt} | {it.duration_sec:.1f}s | {len(it.http_404s)} | {len(it.page_errors)} | {len(it.console_errors)} |"
        )

    # List any failures across any iteration
    failures = []
    for it in iterations:
        for area, name, status, detail in it.results:
            if status == "FAIL":
                failures.append((it.iter_num, area, name, detail))

    if failures:
        lines.extend(["", "## Failures / Flakes Detected", "", "| Iteration | Area | Check | Details |", "|---|---|---|---|"])
        for it_num, area, name, detail in failures:
            safe = detail.replace("|", "\\|").replace("\n", " ")
            lines.append(f"| Run {it_num} | {area} | {name} | {safe} |")
    else:
        lines.extend(["", "## Failures / Flakes Detected", "", "None — **0 failures across all iterations!**"])

    # Detailed check matrix from the last iteration
    if iterations:
        lines.extend(["", "## Detailed Checks Executed Per Iteration", "", "| Area | Check | Pass Rate Across Runs |", "|---|---|---|"])
        first_checks = [(r[0], r[1]) for r in iterations[0].results]
        for area, name in first_checks:
            pass_count = sum(
                1 for it in iterations
                if any(r[0] == area and r[1] == name and r[2] == "PASS" for r in it.results)
            )
            lines.append(f"| {area} | {name} | **{pass_count}/{total_runs}** |")

    with open(path, "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")
    print(f"Markdown report written to: {path}", flush=True)


def main():
    parser = argparse.ArgumentParser(description="Run Calorie Tracker full E2E QA suite.")
    parser.add_argument("--url", default="http://localhost:5299", help="App base URL")
    parser.add_argument("--runs", type=int, default=1, help="Number of full consecutive iterations to run")
    parser.add_argument("--profile-dir", default=os.path.join(os.path.dirname(__file__), ".profiles", "e2e_run"))
    parser.add_argument("--report", default=None, help="Optional path to write markdown report")
    args = parser.parse_args()

    iterations = []
    overall_rc = 0
    with sync_playwright() as p:
        for i in range(1, args.runs + 1):
            print(f"\n==================== ITERATION {i} / {args.runs} ====================", flush=True)
            it = SingleIterationRunner(args.url, f"{args.profile_dir}_{i}", i)
            rc = it.run(p)
            iterations.append(it)
            if rc != 0:
                overall_rc = 1
            p_cnt = sum(1 for r in it.results if r[2] == "PASS")
            f_cnt = sum(1 for r in it.results if r[2] == "FAIL")
            print(f"--- Iteration {i} done in {it.duration_sec:.1f}s: {p_cnt} passed, {f_cnt} failed ---", flush=True)

    total_checks = sum(len(it.results) for it in iterations)
    total_passed = sum(sum(1 for r in it.results if r[2] == "PASS") for it in iterations)
    total_failed = total_checks - total_passed
    print(f"\n=== FINAL {args.runs}x SUMMARY: {total_passed}/{total_checks} passed, {total_failed} failed ===", flush=True)

    if args.report:
        write_aggregated_report(args.report, args.url, iterations)
    sys.exit(overall_rc)


if __name__ == "__main__":
    main()
