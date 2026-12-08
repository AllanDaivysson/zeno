; Ganchos do instalador NSIS do Zeno (bundle.windows.nsis.installerHooks).
; O instalador roda como administrador (perMachine). Ver docs/ARQUITETURA-PRIVILEGIOS.md.

!macro NSIS_HOOK_PREINSTALL
  ; Atualização: o monitor elevado (tarefa agendada) mantém zeno-service.exe aberto.
  nsExec::Exec '"$SYSDIR\taskkill.exe" /F /IM zeno-service.exe'
  Pop $0
!macroend

!macro NSIS_HOOK_POSTINSTALL
  ; Cria a tarefa do monitor (só leitura) para o usuário que instalou e migra o início
  ; automático antigo (tarefa "Zeno" elevada) para HKCU\...\Run. Falha aqui não impede o uso:
  ; a interface mostra "Concluir configuração".
  nsExec::ExecToLog '"$INSTDIR\zeno-service.exe" --install-task'
  Pop $0
!macroend

!macro NSIS_HOOK_PREUNINSTALL
  ; Remove as tarefas do monitor e desfaz uma limpeza de driver (DDU) agendada e não executada.
  nsExec::ExecToLog '"$INSTDIR\zeno-service.exe" --uninstall-task'
  Pop $0
  nsExec::Exec '"$SYSDIR\taskkill.exe" /F /IM zeno-service.exe'
  Pop $0
  ; Início automático da interface (o valor só existe na conta de quem ligou a opção).
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "Zeno"
!macroend
