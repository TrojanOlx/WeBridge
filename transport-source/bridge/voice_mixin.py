# -*- coding: utf-8 -*-
"""Bridge runtime mixin: VoiceMixin."""
import engine as G


class VoiceMixin:

    def send_voice_reply(self, text, who, username, cancelled=None, outcome=None, before_recording=None):
        if not self.group_is_alive(username) or not self.account_send_allowed('自动语音'):
            return False
        if not self.send_policy_allows(username, who):
            return False
        if cancelled is not None and cancelled():
            if outcome is not None:
                outcome.update(Status='failed', Error='语音测试已取消')
            return False
        hwnd = int(self.ACCOUNT.get('hwnd') or 0)
        if not hwnd:
            return False

        def prepare():
            if not self.send_policy_allows(username, who):
                return ''
            if (not self.group_is_alive(username) or not self.sticker_quarantine_allows(username, who) or (not self.account_send_allowed('自动语音发送前'))) or int(self.ACCOUNT.get('hwnd') or 0) != hwnd:
                return ''
            with self.gui_lock:
                import bg_sender
                from send_input import is_blank

                # No global search or window activation on a different desktop.
                keys = self.aliases_for(username, who)
                info = bg_sender.read_ui(hwnd)
                if info['chat'] not in keys:
                    matches = [row for name, row in info['rows'] if name in keys]
                    if len(matches) != 1 or not self.wechat_window_alive():
                        G.log('自动语音：未找到唯一目标会话，保留当前窗口')
                        return ''
                    if not bg_sender.open_chat(bg_sender.WeChatSender(hwnd), keys, log=G.log):
                        return ''
                    info = bg_sender.read_ui(hwnd)
                current = info['chat']
                if (not current or current not in keys or not self.wechat_window_alive()
                        or self.ACCOUNT.get('hwnd') != hwnd or not self.account_send_allowed('语音录制前')):
                    return ''
                if not isinstance(info['value'], str) or not is_blank(info['value']):
                    G.log('自动语音：无法确认微信输入框为空')
                    return ''
                if before_recording is not None:
                    before_recording()
                return current
        return G.voice_reply.deliver(G.ROOT, text, hwnd, prepare, G.log, cancelled=cancelled, outcome=outcome, send_lock=self.send_lock)

    def voice_test_loop(self):
        while True:
            try:
                G.voice_send_test.process_pending(G.ROOT, self.send_voice_reply)
            except Exception:
                pass
            G.time.sleep(0.25)
