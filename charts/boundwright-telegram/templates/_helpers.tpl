{{- define "boundwright-telegram.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{- define "boundwright-telegram.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name (include "boundwright-telegram.name" .) | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}

{{- define "boundwright-telegram.labels" -}}
helm.sh/chart: {{ .Chart.Name }}-{{ .Chart.Version | replace "+" "_" }}
app.kubernetes.io/name: {{ include "boundwright-telegram.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{- define "boundwright-telegram.selectorLabels" -}}
app.kubernetes.io/name: {{ include "boundwright-telegram.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- define "boundwright-telegram.image" -}}
{{- $digest := required "image.digest is required; the Telegram chart refuses a mutable image tag" .Values.image.digest -}}
{{- printf "%s@%s" .Values.image.repository $digest }}
{{- end }}
