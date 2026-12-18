# Cobertura de facturas SUNAT — OmniStock

## Alcance implementado

OmniStock emite actualmente facturas UBL 2.1 para el escenario que su modelo de ventas representa: venta interna en Perú (Catálogo 51, código 0101), en PEN, con líneas gravadas al IGV general del 18 %, y pago al contado o al crédito mediante cronograma de cuotas.

La aceptación tributaria también depende de condiciones externas al XML: estado activo y habido del RUC emisor, autorización como emisor electrónico, credenciales SOL, certificado digital vigente y correspondiente al emisor, serie autorizada, y reglas vigentes del ambiente SUNAT. El validador local no puede certificar esas condiciones externas.

## Matriz de controles del XML

| Área | Ruta / condición | Control en OmniStock |
| --- | --- | --- |
| Estructura | raíz UBL Invoice, UBLVersionID 2.1, CustomizationID 2.0 | XSD UBL 2.1 y contrato local |
| Tipo de operación | ProfileID 0101 y InvoiceTypeCode@listID 0101 | Generación y validación obligatoria |
| Tipo de comprobante | InvoiceTypeCode 01 y atributos del Catálogo 01 | Generación y validación |
| Identificación | serie F###, correlativo de ocho dígitos, fecha y hora | Generación y validación |
| Moneda | DocumentCurrencyCode PEN | Generación y validación |
| Firma | firma XMLDSig dentro de UBLExtensions y referencia cac:Signature | Firma y validación UBL |
| Emisor | RUC en PartyIdentification y PartyTaxScheme; RegistrationName en PartyTaxScheme y PartyLegalEntity | Generación y validación |
| Local de emisión | AddressTypeCode 0000 para domicilio fiscal | Generación y validación; no equivale a un código de sucursal |
| Receptor | RUC en PartyIdentification y CompanyID; RegistrationName en PartyTaxScheme y PartyLegalEntity | Generación y validación |
| Pago contado | PaymentTerms/ID=FormaPago, PaymentMeansID=Contado | Generación y validación |
| Pago crédito | PaymentTerms/ID=FormaPago, PaymentMeansID=Credito, saldo pendiente y cuotas CuotaNNN con importe y vencimiento | Generación desde el cronograma y validación de sumas, secuencia y fechas |
| Líneas | cantidad, unidad UBL, precio, descripción, identificador y tributo IGV | Generación y validación |
| Descuentos por línea | AllowanceCharge cuando el valor de línea es menor al precio extendido | Generación y validación UBL |
| Impuestos y totales | subtotales IGV, bases, impuesto total y totales monetarios | Comprobación de consistencia aritmética |

## Límites actuales que no deben confundirse con soporte completo

El generador de facturas no modela todavía todas las modalidades tributarias del Catálogo 51 ni todos los bloques condicionales UBL. No se debe asumir que están cubiertos:

- Exportaciones y operaciones con tipo de operación distinto de 0101.
- Detracciones, percepciones, retenciones u otros tributos especiales.
- Operaciones exoneradas, inafectas, gratuitas o con ISC/ICBPER.
- Anticipos, documentos relacionados, guías de remisión, cargos/descuentos globales y otros datos condicionales.
- Monedas distintas de PEN.
- Emisión desde un establecimiento anexo distinto del domicilio fiscal: requiere el código de local anexo declarado ante SUNAT; 0000 identifica el domicilio fiscal.

Si una venta requiere una de esas condiciones, debe ampliarse el modelo de venta y el XML antes de habilitar su emisión. No debe enviarse un XML genérico 0101 para una operación tributaria diferente.

## Reglas que motivan esta corrección

- SUNAT publica las reglas de validación CPE y sus actualizaciones en la sección Guías y Manuales.
- El error 3205 se dispara cuando falta InvoiceTypeCode@listID, aunque ProfileID exista.
- El error 3244 se dispara cuando falta PaymentTerms con ID FormaPago; por eso se incorpora el bloque de pago al contado o al crédito.
- La guía UBL 2.1 de SUNAT documenta ProfileID para el tipo de operación y los nodos tributarios de la factura.

La cobertura debe revisarse de nuevo cada vez que SUNAT actualice su archivo de reglas de validación.
