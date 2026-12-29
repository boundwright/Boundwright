{{/*
Common labels. One chart, one owner of desired state (infrastructure-management.md §6).
*/}}
{{- define "boundwright-control-plane.labels" -}}
app.kubernetes.io/name: {{ .Chart.Name }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" }}
{{- with .Values.commonLabels }}
{{ toYaml . }}
{{- end }}
{{- end -}}

{{/* The deployment must name immutable content. */}}
{{- define "boundwright-control-plane.image" -}}
{{- if not .Values.image.repository -}}
{{- fail "image.repository is required" -}}
{{- end -}}
{{- if not (regexMatch `^sha256:[a-f0-9]{64}$` (toString .Values.image.digest)) -}}
{{- fail "image.digest must be a sha256 digest; a tag-only Control Plane image is not reproducible (SEC-08)" -}}
{{- end -}}
{{ .Values.image.repository }}@{{ .Values.image.digest }}
{{- end -}}
