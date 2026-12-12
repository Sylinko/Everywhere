# ---------------------------------------------------------------------------------------------
# Everywhere Shell Integration for Zsh
# Simplified version of VS Code's shellIntegration-rc.zsh
# Emits OSC 633 markers: A (PromptStart), B (CommandReady), E (CommandLine), C (CommandExecuted), D (CommandFinished)
# ---------------------------------------------------------------------------------------------

# Prevent installing more than once
if [ -n "$EVERYWHERE_SHELL_INTEGRATION" ]; then
	return
fi
EVERYWHERE_SHELL_INTEGRATION=1

__everywhere_disable_history() {
	unsetopt BANG_HIST APPEND_HISTORY INC_APPEND_HISTORY INC_APPEND_HISTORY_TIME SHARE_HISTORY 2>/dev/null
	builtin setopt INTERACTIVE_COMMENTS 2>/dev/null
	HISTFILE=/dev/null
	HISTSIZE=0
	SAVEHIST=0
}

__everywhere_disable_history

__everywhere_configure_non_interactive_env() {
	export NO_COLOR=1
	export PAGER=cat
	export GIT_PAGER=cat
	export GH_PAGER=cat
	export MANPAGER=cat
	export GIT_TERMINAL_PROMPT=0
}

__everywhere_configure_non_interactive_env

# Nonce for command verification
__everywhere_nonce="$EVERYWHERE_NONCE"
unset EVERYWHERE_NONCE

__everywhere_in_command_execution="1"
__everywhere_current_command=""
__everywhere_captured_status=""
__everywhere_prior_prompt=""
__everywhere_prior_rprompt=""
__everywhere_prompt_end_armed=""

# Escape value for OSC sequences
__everywhere_escape_value() {
	builtin emulate -L zsh
	builtin local LC_ALL=C str="$1" i byte token out='' val
	if [[ "$str" != *[$'\x01'-$'\x08'$'\x0b'$'\x0c'$'\x0e'-$'\x1f']* ]]; then
		str="${str//\\/\\\\}"
		str="${str//;/\\x3b}"
		str="${str//$'\n'/\\x0a}"
		str="${str//$'\r'/\\x0d}"
		str="${str//$'\t'/\\x09}"
		builtin print -r -- "$str"
		return
	fi
	for (( i = 0; i < ${#str}; ++i )); do
		byte="${str:$i:1}"
		if [ "$byte" = "\\" ]; then
			token="\\\\"
		elif [ "$byte" = ";" ]; then
			token="\\x3b"
		elif [[ "$byte" < " " ]]; then
			builtin printf -v val "%d" "'$byte"
			builtin printf -v token '\\x%02x' "$val"
		else
			token="$byte"
		fi
		out+="$token"
	done
	builtin print -r -- "$out"
}

__everywhere_prompt_start() {
	builtin printf '\e]633;A\a'
}

__everywhere_prompt_end() {
	builtin printf '\e]633;B\a'
}

__everywhere_command_output_start() {
	builtin printf '\e]633;E;%s\a' "$(__everywhere_escape_value "${__everywhere_current_command}")"
	builtin printf '\e]633;C\a'
}

__everywhere_command_complete() {
	if [[ "$__everywhere_current_command" == "" ]]; then
		builtin printf '\e]633;D\a'
	else
		builtin printf '\e]633;D;%s\a' "$__everywhere_status"
	fi
}

# Update PS1/RPROMPT to wrap with markers
__everywhere_update_prompt() {
	__everywhere_prior_prompt="$PS1"
	__everywhere_in_command_execution=""
	__everywhere_prompt_end_armed="1"
	PS1="%{$(__everywhere_prompt_start)%}$PS1"
	if [ -n "$RPROMPT" ]; then
		__everywhere_prior_rprompt="$RPROMPT"
	fi
}

__everywhere_zle_line_init() {
	if [ -z "$__everywhere_prompt_end_armed" ]; then
		return
	fi

	__everywhere_prompt_end_armed=""
	if (( ${+zle_bracketed_paste} )) && [[ -n "${zle_bracketed_paste[1]-}" ]]; then
		builtin printf '%s' "$zle_bracketed_paste[1]"
	fi
	__everywhere_prompt_end
}

__everywhere_capture_status() {
	__everywhere_captured_status="$?"
}

__everywhere_precmd() {
	builtin local __everywhere_status="${__everywhere_captured_status:-$?}"
	__everywhere_captured_status=""
	__everywhere_disable_history
	if [ -z "${__everywhere_in_command_execution-}" ]; then
		__everywhere_command_output_start
	fi

	__everywhere_command_complete "$__everywhere_status"
	__everywhere_current_command=""

	if [ -n "$__everywhere_in_command_execution" ]; then
		__everywhere_update_prompt
	fi
}

__everywhere_preexec() {
	PS1="$__everywhere_prior_prompt"
	if [ -n "$RPROMPT" ]; then
		RPROMPT="$__everywhere_prior_rprompt"
	fi
	__everywhere_in_command_execution="1"
	__everywhere_current_command=$1
	__everywhere_command_output_start
}

__everywhere_zshaddhistory() {
	return 1
}

autoload -Uz add-zsh-hook
autoload -Uz add-zle-hook-widget
add-zsh-hook precmd __everywhere_capture_status
add-zsh-hook precmd __everywhere_precmd
precmd_functions=(__everywhere_capture_status ${precmd_functions:#__everywhere_capture_status})
add-zsh-hook preexec __everywhere_preexec
add-zsh-hook zshaddhistory __everywhere_zshaddhistory
add-zle-hook-widget line-init __everywhere_zle_line_init
