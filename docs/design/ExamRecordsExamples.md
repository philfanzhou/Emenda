# Private exam record examples (formatVersion 1)

**Synthetic examples for the target specification.** These examples illustrate [ExamRecords.md](ExamRecords.md) and [ExamRecords.v1.schema.json](ExamRecords.v1.schema.json). Every identifier, name, page, answer and timestamp is synthetic. The planning dimensions used by E15 fixtures (for example 13 and 11 pages, 37 and 19 questions, 60 response positions per paper) are illustration only and never format limits or business rules; the examples below use small papers plus one 13-page partial inventory.

Each valid example is a complete document body and validates against the formatVersion 1 schema. A fact member cites `source.evidence[].id`; deterministic `derivation` facts may carry an empty evidence array while all other origins require at least one reference. Identity of the learner and exam belongs to the storage row and never appears in the body.

## 1. Full paper

Complete capture with all pages checked, complete answer-area and evaluation coverage, full activity context, guidance provenance, namespaced extensions, verified-crop and coarse-region locators, independent original and review marking, shared mark and score group.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "guidance": {
    "name": "emenda-exam-records",
    "version": "1.0.0",
    "digest": "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee"
  },
  "extensions": {
    "example.fixture": {
      "tag": "synthetic-full-paper",
      "note": "Opaque extension content preserved verbatim."
    }
  },
  "source": {
    "recordContext": {
      "stage": {
        "value": "formal_exam",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-page-1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "independence": {
        "value": "independent",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-page-3"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      },
      "help": {
        "value": "none",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-page-3"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      },
      "attemptCount": {
        "value": 1,
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-page-3"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      },
      "performanceTime": {
        "value": {
          "seconds": 5400,
          "precision": "approximate"
        },
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-page-3"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      },
      "reviewOrigin": {
        "value": "teacher",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-page-3"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:12:00Z"
      },
      "markOrigin": {
        "value": "teacher",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-page-3"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:12:00Z"
      },
      "scoreStatus": {
        "value": "recorded",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-page-3"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:12:00Z"
      },
      "confirmationScope": {
        "value": "selected_facts",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-page-3"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      }
    },
    "times": {
      "examDate": "2026-06-10",
      "markingTime": "2026-06-11T08:00:00Z",
      "analysisTime": "2026-06-12T09:14:00Z",
      "persistenceTime": "2026-06-12T09:15:10Z"
    },
    "evidence": [
      {
        "id": "ev-page-1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      },
      {
        "id": "ev-coarse-q2",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "coarse_region",
          "region": {
            "x": 0.08,
            "y": 0.52,
            "width": 0.84,
            "height": 0.3
          }
        }
      },
      {
        "id": "ev-crop-q1",
        "pageId": "22222222-2222-4222-8222-222222222222",
        "sourceVersion": "page-v1",
        "sourceDigest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
        "locator": {
          "kind": "verified_crop",
          "region": {
            "x": 0.1,
            "y": 0.15,
            "width": 0.35,
            "height": 0.22
          },
          "regionId": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
          "cropDigest": "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
        }
      },
      {
        "id": "ev-page-3",
        "pageId": "33333333-3333-4333-8333-333333333333",
        "sourceVersion": "page-v1",
        "sourceDigest": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 3,
      "covered": 3,
      "gaps": []
    },
    "questions": {
      "total": 2,
      "covered": 2,
      "gaps": []
    },
    "answerAreas": {
      "total": 3,
      "covered": 3,
      "gaps": []
    },
    "evaluation": {
      "total": 3,
      "covered": 3,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
      "role": "question",
      "width": 1200,
      "height": 1700
    },
    {
      "pageId": "22222222-2222-4222-8222-222222222222",
      "order": 2,
      "digest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
      "role": "answer_card",
      "width": 1200,
      "height": 1700
    },
    {
      "pageId": "33333333-3333-4333-8333-333333333333",
      "order": 3,
      "digest": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
      "role": "answer_card",
      "width": 1200,
      "height": 1700
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "paperSection": {
        "value": "A",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-coarse-q2"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "printedNumber": {
        "value": "12",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-coarse-q2"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "statement": {
        "value": "Solve 2x + 3 = 11.",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-coarse-q2"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "referenceAnswer": {
        "value": "x = 4",
        "origin": "review",
        "status": "verified",
        "evidence": [
          "ev-crop-q1"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:12:00Z"
      },
      "maximumScore": {
        "value": 5,
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-coarse-q2"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "responsePositions": [
        {
          "ref": "q1.r1",
          "printedLabel": {
            "value": "(1)",
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-crop-q1"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-01"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "response": {
            "state": {
              "value": "answered",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-crop-q1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "verbatimText": {
              "value": "2x + 3 = 11, so x = 4",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-crop-q1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "normalizedText": {
              "value": "2x+3=11; x=4",
              "origin": "derivation",
              "status": "verified",
              "evidence": [],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "process": {
              "value": "2x + 3 = 11; 2x = 8",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-crop-q1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "finalAnswer": {
              "value": "x = 4",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-crop-q1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "marginNote": {
              "value": "check: 2(4) + 3 = 11",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-crop-q1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "images": [
              {
                "ref": "img-q1-r1",
                "digest": "1111111111111111111111111111111111111111111111111111111111111111",
                "mediaType": "image/png",
                "evidence": [
                  "ev-crop-q1"
                ],
                "description": "Synthetic verified crop of response 1."
              }
            ],
            "uncertainty": {
              "value": "none",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-crop-q1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "uncertaintyNote": {
              "value": "Handwriting is legible.",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-crop-q1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "missingEvidence": []
          },
          "originalMarking": [
            {
              "id": "q1.m1",
              "value": {
                "value": 5,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-crop-q1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "maximum": {
                "value": 5,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-crop-q1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "basis": {
                "value": "recorded",
                "origin": "original_evidence",
                "status": "verified",
                "evidence": [
                  "ev-crop-q1"
                ],
                "recordedBy": {
                  "role": "service",
                  "ref": "service:emenda-archive"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "notation": {
                "value": "5/5",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-crop-q1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              }
            }
          ],
          "reviewMarking": [
            {
              "id": "q1.rm1",
              "value": {
                "value": 5,
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-crop-q1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "maximum": {
                "value": 5,
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-crop-q1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "basis": {
                "value": "recorded",
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-crop-q1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "notation": {
                "value": "5/5",
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-crop-q1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              }
            }
          ],
          "observations": [
            {
              "id": "q1.o1",
              "kind": {
                "value": "strength",
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-crop-q1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "text": {
                "value": "Correct inverse operation shown.",
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-crop-q1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              }
            }
          ]
        }
      ]
    },
    {
      "ref": "q2",
      "paperSection": {
        "value": "A",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-page-1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "printedNumber": {
        "value": "13",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-page-1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "statement": {
        "value": "State the two roots.",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-page-1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "referenceAnswer": {
        "value": "x = 2 or x = -3",
        "origin": "review",
        "status": "verified",
        "evidence": [
          "ev-page-3"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:12:00Z"
      },
      "maximumScore": {
        "value": 2,
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-page-1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "subparts": [
        {
          "ref": "q2.a",
          "printedPath": {
            "value": "13(1)",
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-page-3"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-01"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "referenceAnswer": {
            "value": "x = 2",
            "origin": "review",
            "status": "verified",
            "evidence": [
              "ev-page-3"
            ],
            "recordedBy": {
              "role": "teacher",
              "ref": "teacher:demo-01"
            },
            "recordedAt": "2026-06-12T09:12:00Z"
          },
          "maximumScore": {
            "value": 1,
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-page-1"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-01"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "responsePositions": [
            {
              "ref": "q2.a.r1",
              "printedLabel": {
                "value": "(1)",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-page-3"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "response": {
                "state": {
                  "value": "answered",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-page-3"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-01"
                  },
                  "recordedAt": "2026-06-12T09:15:00Z"
                },
                "verbatimText": {
                  "value": "x = 2",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-page-3"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-01"
                  },
                  "recordedAt": "2026-06-12T09:15:00Z"
                },
                "normalizedText": {
                  "value": "x=2",
                  "origin": "derivation",
                  "status": "verified",
                  "evidence": [],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-01"
                  },
                  "recordedAt": "2026-06-12T09:15:00Z"
                },
                "finalAnswer": {
                  "value": "x = 2",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-page-3"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-01"
                  },
                  "recordedAt": "2026-06-12T09:15:00Z"
                },
                "uncertainty": {
                  "value": "none",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-page-3"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-01"
                  },
                  "recordedAt": "2026-06-12T09:15:00Z"
                },
                "missingEvidence": []
              }
            }
          ]
        },
        {
          "ref": "q2.b",
          "printedPath": {
            "value": "13(2)",
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-page-3"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-01"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "referenceAnswer": {
            "value": "x = -3",
            "origin": "review",
            "status": "verified",
            "evidence": [
              "ev-page-3"
            ],
            "recordedBy": {
              "role": "teacher",
              "ref": "teacher:demo-01"
            },
            "recordedAt": "2026-06-12T09:12:00Z"
          },
          "maximumScore": {
            "value": 1,
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-page-1"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-01"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "responsePositions": [
            {
              "ref": "q2.b.r1",
              "printedLabel": {
                "value": "(2)",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-page-3"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "response": {
                "state": {
                  "value": "answered",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-page-3"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-01"
                  },
                  "recordedAt": "2026-06-12T09:15:00Z"
                },
                "verbatimText": {
                  "value": "x = -3",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-page-3"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-01"
                  },
                  "recordedAt": "2026-06-12T09:15:00Z"
                },
                "normalizedText": {
                  "value": "x=-3",
                  "origin": "derivation",
                  "status": "verified",
                  "evidence": [],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-01"
                  },
                  "recordedAt": "2026-06-12T09:15:00Z"
                },
                "finalAnswer": {
                  "value": "x = -3",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-page-3"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-01"
                  },
                  "recordedAt": "2026-06-12T09:15:00Z"
                },
                "uncertainty": {
                  "value": "none",
                  "origin": "transcription",
                  "status": "verified",
                  "evidence": [
                    "ev-page-3"
                  ],
                  "recordedBy": {
                    "role": "agent",
                    "ref": "agent:reader-01"
                  },
                  "recordedAt": "2026-06-12T09:15:00Z"
                },
                "missingEvidence": []
              }
            }
          ]
        }
      ],
      "sharedMarks": [
        {
          "id": "q2.sm1",
          "value": {
            "value": 2,
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-page-3"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-01"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "maximum": {
            "value": 2,
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-page-3"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-01"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "basis": {
            "value": "recorded",
            "origin": "original_evidence",
            "status": "verified",
            "evidence": [
              "ev-page-3"
            ],
            "recordedBy": {
              "role": "service",
              "ref": "service:emenda-archive"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "notation": {
            "value": "2/2",
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-page-3"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-01"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "appliesTo": [
            "q2.a.r1",
            "q2.b.r1"
          ]
        }
      ],
      "scoreGroups": [
        {
          "id": "q2.sg1",
          "members": [
            "q2.sm1"
          ],
          "earned": {
            "value": 2,
            "origin": "derivation",
            "status": "verified",
            "evidence": [],
            "recordedBy": {
              "role": "service",
              "ref": "service:emenda-archive"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "maximum": {
            "value": 2,
            "origin": "derivation",
            "status": "verified",
            "evidence": [],
            "recordedBy": {
              "role": "service",
              "ref": "service:emenda-archive"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "basis": {
            "value": "reconstructed",
            "origin": "derivation",
            "status": "verified",
            "evidence": [],
            "recordedBy": {
              "role": "service",
              "ref": "service:emenda-archive"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          }
        }
      ],
      "observations": [
        {
          "id": "q2.o1",
          "kind": {
            "value": "note",
            "origin": "review",
            "status": "verified",
            "evidence": [
              "ev-page-3"
            ],
            "recordedBy": {
              "role": "teacher",
              "ref": "teacher:demo-01"
            },
            "recordedAt": "2026-06-12T09:12:00Z"
          },
          "text": {
            "value": "One shared mark applies to both blanks and is counted once.",
            "origin": "review",
            "status": "verified",
            "evidence": [
              "ev-page-3"
            ],
            "recordedBy": {
              "role": "teacher",
              "ref": "teacher:demo-01"
            },
            "recordedAt": "2026-06-12T09:12:00Z"
          }
        }
      ]
    }
  ]
}
```

## 2. Partial capture

Pages 1 and 2 were inspected; pages 3–13 remain unchecked. The inspected pages show a printed outline of four questions and six answer positions, so the body declares question containers `q2`, `q3` and `q4` and response-position containers `q2.r1`, `q3.r1`, `q4.r1` and `q4.r2` with no captured facts (`response: {}`): they are declared from inspection but not captured. Only `q1` and its first response position carry captured facts; `q1.r2` is pending with a missing answer region and a coarse locator. The other three questions and four answer positions are declared but not captured and appear as unchecked gaps; anything on the unchecked pages beyond the declared inventory is undiscovered, unknown and not counted. `guidance` is explicitly `null` (no guidance package applied). `help`, `attemptCount`, `performanceTime`, `independence`, `reviewOrigin` and `markOrigin` are omitted and therefore unknown, not defaults. Every coverage total equals the declared containers (13 pages, 4 questions, 6 answer areas, 6 evaluation units) and reports gaps over the declared inventory only.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "guidance": null,
  "source": {
    "recordContext": {
      "stage": {
        "value": "practice",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "scoreStatus": {
        "value": "pending",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "confirmationScope": {
        "value": "none",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      }
    },
    "times": {
      "examDate": "2026-06-10",
      "analysisTime": "2026-06-12T09:14:00Z",
      "persistenceTime": "2026-06-12T09:15:10Z"
    },
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "00000001-1111-4111-8111-000000000001",
        "sourceVersion": "page-v1",
        "sourceDigest": "0101010101010101010101010101010101010101010101010101010101010101",
        "locator": {
          "kind": "page"
        }
      },
      {
        "id": "ev-p2",
        "pageId": "00000002-1111-4111-8111-000000000002",
        "sourceVersion": "page-v1",
        "sourceDigest": "0202020202020202020202020202020202020202020202020202020202020202",
        "locator": {
          "kind": "coarse_region",
          "region": {
            "x": 0.12,
            "y": 0.2,
            "width": 0.72,
            "height": 0.48
          }
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 13,
      "covered": 2,
      "gaps": [
        {
          "kind": "unchecked",
          "count": 11
        }
      ]
    },
    "questions": {
      "total": 4,
      "covered": 1,
      "gaps": [
        {
          "kind": "unchecked",
          "count": 3
        }
      ]
    },
    "answerAreas": {
      "total": 6,
      "covered": 1,
      "gaps": [
        {
          "kind": "missing_region",
          "count": 1,
          "note": "Answer line is cut off at the page edge."
        },
        {
          "kind": "unchecked",
          "count": 4
        }
      ]
    },
    "evaluation": {
      "total": 6,
      "covered": 1,
      "gaps": [
        {
          "kind": "pending_review",
          "count": 1
        },
        {
          "kind": "unchecked",
          "count": 4
        }
      ]
    }
  },
  "pages": [
    {
      "pageId": "00000001-1111-4111-8111-000000000001",
      "order": 1,
      "digest": "0101010101010101010101010101010101010101010101010101010101010101",
      "role": "question"
    },
    {
      "pageId": "00000002-1111-4111-8111-000000000002",
      "order": 2,
      "digest": "0202020202020202020202020202020202020202020202020202020202020202",
      "role": "answer_card"
    },
    {
      "pageId": "00000003-1111-4111-8111-000000000003",
      "order": 3,
      "digest": "0303030303030303030303030303030303030303030303030303030303030303"
    },
    {
      "pageId": "00000004-1111-4111-8111-000000000004",
      "order": 4,
      "digest": "0404040404040404040404040404040404040404040404040404040404040404"
    },
    {
      "pageId": "00000005-1111-4111-8111-000000000005",
      "order": 5,
      "digest": "0505050505050505050505050505050505050505050505050505050505050505"
    },
    {
      "pageId": "00000006-1111-4111-8111-000000000006",
      "order": 6,
      "digest": "0606060606060606060606060606060606060606060606060606060606060606"
    },
    {
      "pageId": "00000007-1111-4111-8111-000000000007",
      "order": 7,
      "digest": "0707070707070707070707070707070707070707070707070707070707070707"
    },
    {
      "pageId": "00000008-1111-4111-8111-000000000008",
      "order": 8,
      "digest": "0808080808080808080808080808080808080808080808080808080808080808"
    },
    {
      "pageId": "00000009-1111-4111-8111-000000000009",
      "order": 9,
      "digest": "0909090909090909090909090909090909090909090909090909090909090909"
    },
    {
      "pageId": "00000010-1111-4111-8111-000000000010",
      "order": 10,
      "digest": "0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a"
    },
    {
      "pageId": "00000011-1111-4111-8111-000000000011",
      "order": 11,
      "digest": "0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b"
    },
    {
      "pageId": "00000012-1111-4111-8111-000000000012",
      "order": 12,
      "digest": "0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c"
    },
    {
      "pageId": "00000013-1111-4111-8111-000000000013",
      "order": 13,
      "digest": "0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "paperSection": {
        "value": "II",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "printedNumber": {
        "value": "1",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "statement": {
        "value": "Write the chemical formula of water.",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "responsePositions": [
        {
          "ref": "q1.r1",
          "printedLabel": {
            "value": "(1)",
            "origin": "transcription",
            "status": "verified",
            "evidence": [
              "ev-p1"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-01"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "response": {
            "state": {
              "value": "answered",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "verbatimText": {
              "value": "H2O",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "normalizedText": {
              "value": "H2O",
              "origin": "derivation",
              "status": "verified",
              "evidence": [],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "finalAnswer": {
              "value": "H2O",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "uncertainty": {
              "value": "none",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "missingEvidence": []
          },
          "originalMarking": [
            {
              "id": "q1.m1",
              "value": {
                "value": 1,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "maximum": {
                "value": 1,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "basis": {
                "value": "direct",
                "origin": "original_evidence",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "service",
                  "ref": "service:emenda-archive"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "notation": {
                "value": "1",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              }
            }
          ]
        },
        {
          "ref": "q1.r2",
          "printedLabel": {
            "value": "(2)",
            "origin": "transcription",
            "status": "pending",
            "evidence": [
              "ev-p2"
            ],
            "recordedBy": {
              "role": "agent",
              "ref": "agent:reader-01"
            },
            "recordedAt": "2026-06-12T09:15:00Z"
          },
          "response": {
            "state": {
              "value": "pending",
              "origin": "transcription",
              "status": "pending",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "uncertainty": {
              "value": "incomplete",
              "origin": "transcription",
              "status": "pending",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "missingEvidence": [
              {
                "value": "missing_region",
                "origin": "transcription",
                "status": "pending",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z",
                "note": "Answer line is cut off at the page edge."
              }
            ]
          }
        }
      ]
    },
    {
      "ref": "q2",
      "responsePositions": [
        {
          "ref": "q2.r1",
          "response": {}
        }
      ]
    },
    {
      "ref": "q3",
      "responsePositions": [
        {
          "ref": "q3.r1",
          "response": {}
        }
      ]
    },
    {
      "ref": "q4",
      "responsePositions": [
        {
          "ref": "q4.r1",
          "response": {}
        },
        {
          "ref": "q4.r2",
          "response": {}
        }
      ]
    }
  ]
}
```

## 3. Unscored paper

`scoreStatus` is explicitly `unscored`, `markOrigin` is `none`, and the marking arrays are explicitly empty. An unscored paper is not a zero score and not missing evidence.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {
      "stage": {
        "value": "formal_exam",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "help": {
        "value": "none",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      },
      "scoreStatus": {
        "value": "unscored",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "markOrigin": {
        "value": "none",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      },
      "confirmationScope": {
        "value": "selected_facts",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      }
    },
    "times": {
      "examDate": "2026-06-10",
      "analysisTime": "2026-06-12T09:14:00Z",
      "persistenceTime": "2026-06-12T09:15:10Z"
    },
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      },
      {
        "id": "ev-p2",
        "pageId": "22222222-2222-4222-8222-222222222222",
        "sourceVersion": "page-v1",
        "sourceDigest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 2,
      "covered": 2,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
      "role": "question"
    },
    {
      "pageId": "22222222-2222-4222-8222-222222222222",
      "order": 2,
      "digest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
      "role": "answer_card"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "printedNumber": {
        "value": "1",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "statement": {
        "value": "Compute 7 + 5.",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "referenceAnswer": {
        "value": "12",
        "origin": "review",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:12:00Z"
      },
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "state": {
              "value": "answered",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "verbatimText": {
              "value": "7 + 5 = 12",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "normalizedText": {
              "value": "7+5=12",
              "origin": "derivation",
              "status": "verified",
              "evidence": [],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "process": {
              "value": "7 + 5",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "finalAnswer": {
              "value": "12",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "uncertainty": {
              "value": "none",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "missingEvidence": []
          },
          "originalMarking": [],
          "reviewMarking": []
        }
      ]
    }
  ]
}
```

## 4. All-correct paper

Every position has full original and reviewed credit, with complete coverage. An all-correct paper is distinct from an unscored paper and from a paper with no captured answers.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "guidance": {
    "name": "emenda-exam-records",
    "version": "1.0.0",
    "digest": "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee"
  },
  "source": {
    "recordContext": {
      "stage": {
        "value": "formal_exam",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "independence": {
        "value": "independent",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      },
      "help": {
        "value": "none",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      },
      "attemptCount": {
        "value": 1,
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      },
      "performanceTime": {
        "value": {
          "seconds": 1800,
          "precision": "exact"
        },
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      },
      "markOrigin": {
        "value": "teacher",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "scoreStatus": {
        "value": "recorded",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "confirmationScope": {
        "value": "selected_facts",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-p2"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      }
    },
    "times": {
      "examDate": "2026-06-10",
      "markingTime": "2026-06-11T08:00:00Z",
      "analysisTime": "2026-06-12T09:14:00Z",
      "persistenceTime": "2026-06-12T09:15:10Z"
    },
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      },
      {
        "id": "ev-p2",
        "pageId": "22222222-2222-4222-8222-222222222222",
        "sourceVersion": "page-v1",
        "sourceDigest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 2,
      "covered": 2,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 2,
      "covered": 2,
      "gaps": []
    },
    "evaluation": {
      "total": 2,
      "covered": 2,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
      "role": "question"
    },
    {
      "pageId": "22222222-2222-4222-8222-222222222222",
      "order": 2,
      "digest": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
      "role": "answer_card"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "printedNumber": {
        "value": "2",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "statement": {
        "value": "Name both capital cities.",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "referenceAnswer": {
        "value": "(1) Paris; (2) Tokyo",
        "origin": "review",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:12:00Z"
      },
      "maximumScore": {
        "value": 5,
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "state": {
              "value": "answered",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "verbatimText": {
              "value": "Paris",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "finalAnswer": {
              "value": "Paris",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "uncertainty": {
              "value": "none",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "missingEvidence": []
          },
          "originalMarking": [
            {
              "id": "q1.m1",
              "value": {
                "value": 2,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "maximum": {
                "value": 2,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "basis": {
                "value": "direct",
                "origin": "original_evidence",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "service",
                  "ref": "service:emenda-archive"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              }
            }
          ],
          "reviewMarking": [
            {
              "id": "q1.rm1",
              "value": {
                "value": 2,
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "maximum": {
                "value": 2,
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "basis": {
                "value": "recorded",
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              }
            }
          ]
        },
        {
          "ref": "q1.r2",
          "response": {
            "state": {
              "value": "answered",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "verbatimText": {
              "value": "Tokyo",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "finalAnswer": {
              "value": "Tokyo",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "uncertainty": {
              "value": "none",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p2"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "missingEvidence": []
          },
          "originalMarking": [
            {
              "id": "q1.m2",
              "value": {
                "value": 3,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "maximum": {
                "value": 3,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "basis": {
                "value": "direct",
                "origin": "original_evidence",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "service",
                  "ref": "service:emenda-archive"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              }
            }
          ],
          "reviewMarking": [
            {
              "id": "q1.rm2",
              "value": {
                "value": 3,
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "maximum": {
                "value": 3,
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "basis": {
                "value": "recorded",
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p2"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              }
            }
          ]
        }
      ],
      "observations": [
        {
          "id": "q1.o1",
          "kind": {
            "value": "strength",
            "origin": "review",
            "status": "verified",
            "evidence": [
              "ev-p2"
            ],
            "recordedBy": {
              "role": "teacher",
              "ref": "teacher:demo-01"
            },
            "recordedAt": "2026-06-12T09:12:00Z"
          },
          "text": {
            "value": "Both answers are correct and clearly legible.",
            "origin": "review",
            "status": "verified",
            "evidence": [
              "ev-p2"
            ],
            "recordedBy": {
              "role": "teacher",
              "ref": "teacher:demo-01"
            },
            "recordedAt": "2026-06-12T09:12:00Z"
          }
        }
      ]
    }
  ]
}
```

## 5. Blank answer line with full original credit

`response.state` is explicitly `blank_answer_line`, `verbatimText` is an explicit empty string and the original mark is full credit. The blank final line and the full original credit coexist; no null is used.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {
      "stage": {
        "value": "formal_exam",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "markOrigin": {
        "value": "teacher",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "scoreStatus": {
        "value": "recorded",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      }
    },
    "times": {
      "examDate": "2026-06-10",
      "persistenceTime": "2026-06-12T09:15:10Z"
    },
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
      "role": "answer_card"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "printedNumber": {
        "value": "3",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "referenceAnswer": {
        "value": "5",
        "origin": "review",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:12:00Z"
      },
      "maximumScore": {
        "value": 5,
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "state": {
              "value": "blank_answer_line",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "verbatimText": {
              "value": "",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "uncertainty": {
              "value": "none",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "missingEvidence": []
          },
          "originalMarking": [
            {
              "id": "q1.m1",
              "value": {
                "value": 5,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "maximum": {
                "value": 5,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "basis": {
                "value": "recorded",
                "origin": "original_evidence",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "service",
                  "ref": "service:emenda-archive"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "notation": {
                "value": "✓ 5",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              }
            }
          ],
          "reviewMarking": [
            {
              "id": "q1.rm1",
              "value": {
                "value": 5,
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "maximum": {
                "value": 5,
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "basis": {
                "value": "recorded",
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              }
            }
          ],
          "observations": [
            {
              "id": "q1.o1",
              "kind": {
                "value": "note",
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "text": {
                "value": "Blank answer line was awarded full original credit; the original mark is preserved.",
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              }
            }
          ]
        }
      ]
    }
  ]
}
```

## 6. Missing answer region with original zero credit

The answer region was not captured (`state = missing_answer_region`, `missing_region` in `missingEvidence` and an answer-area coverage gap). The original mark is an explicit `0`, a real recorded observation rather than missing data.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {
      "stage": {
        "value": "formal_exam",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "markOrigin": {
        "value": "teacher",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "scoreStatus": {
        "value": "recorded",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      }
    },
    "times": {
      "examDate": "2026-06-10",
      "persistenceTime": "2026-06-12T09:15:10Z"
    },
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 0,
      "gaps": [
        {
          "kind": "missing_region",
          "count": 1,
          "note": "Answer region was not captured."
        }
      ]
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
      "role": "answer_card"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "printedNumber": {
        "value": "4",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "referenceAnswer": {
        "value": "12",
        "origin": "review",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:12:00Z"
      },
      "maximumScore": {
        "value": 5,
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "state": {
              "value": "missing_answer_region",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "uncertainty": {
              "value": "incomplete",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "missingEvidence": [
              {
                "value": "missing_region",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z",
                "note": "Answer region was not captured in the archived image."
              }
            ]
          },
          "originalMarking": [
            {
              "id": "q1.m1",
              "value": {
                "value": 0,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "maximum": {
                "value": 5,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "basis": {
                "value": "recorded",
                "origin": "original_evidence",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "service",
                  "ref": "service:emenda-archive"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "notation": {
                "value": "0",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              }
            }
          ],
          "observations": [
            {
              "id": "q1.o1",
              "kind": {
                "value": "note",
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "text": {
                "value": "Recorded zero mark is a real observation and is not missing data.",
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              }
            }
          ]
        }
      ]
    }
  ]
}
```

## 7. All activity context unknown

`source.recordContext` is `{}` and `times` is omitted. The document is valid and usable: unknown help is not `none`, and a missing attempt count never defaults to `1`.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {},
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "state": {
              "value": "answered",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "finalAnswer": {
              "value": "7",
              "origin": "transcription",
              "status": "unverified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            }
          }
        }
      ]
    }
  ]
}
```

## 8. Human-confirmed correction with supersession

The final-answer fact has `origin = correction` with an explicit `supersedes` pointer, cited evidence and the previous value. A correction confirms only the named fact; the original zero mark remains in `originalMarking` and the later `reviewMarking` records a separate confirmation. It does not rewrite the original mark, the reference answer or unrelated activity context.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {
      "stage": {
        "value": "formal_exam",
        "origin": "original_evidence",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "service",
          "ref": "service:emenda-archive"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "confirmationScope": {
        "value": "selected_facts",
        "origin": "human_confirmation",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:10:00Z"
      }
    },
    "times": {
      "examDate": "2026-06-10",
      "persistenceTime": "2026-06-12T09:15:10Z"
    },
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
      "role": "answer_card"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "printedNumber": {
        "value": "5",
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "referenceAnswer": {
        "value": "9",
        "origin": "review",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "teacher",
          "ref": "teacher:demo-01"
        },
        "recordedAt": "2026-06-12T09:12:00Z"
      },
      "maximumScore": {
        "value": 1,
        "origin": "transcription",
        "status": "verified",
        "evidence": [
          "ev-p1"
        ],
        "recordedBy": {
          "role": "agent",
          "ref": "agent:reader-01"
        },
        "recordedAt": "2026-06-12T09:15:00Z"
      },
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "state": {
              "value": "answered",
              "origin": "transcription",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            },
            "finalAnswer": {
              "value": "9",
              "origin": "correction",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "teacher",
                "ref": "teacher:demo-01"
              },
              "recordedAt": "2026-06-12T09:12:00Z",
              "supersedes": {
                "path": "/questions/0/responsePositions/0/response/finalAnswer",
                "evidence": [
                  "ev-p1"
                ],
                "previousValue": "8",
                "note": "Authorized teacher correction of an ambiguous handwritten digit."
              }
            },
            "uncertainty": {
              "value": "none",
              "origin": "human_confirmation",
              "status": "verified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "teacher",
                "ref": "teacher:demo-01"
              },
              "recordedAt": "2026-06-12T09:12:00Z"
            },
            "missingEvidence": []
          },
          "originalMarking": [
            {
              "id": "q1.m1",
              "value": {
                "value": 0,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "maximum": {
                "value": 1,
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "basis": {
                "value": "recorded",
                "origin": "original_evidence",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "service",
                  "ref": "service:emenda-archive"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              },
              "notation": {
                "value": "0",
                "origin": "transcription",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "agent",
                  "ref": "agent:reader-01"
                },
                "recordedAt": "2026-06-12T09:15:00Z"
              }
            }
          ],
          "reviewMarking": [
            {
              "id": "q1.rm1",
              "value": {
                "value": 1,
                "origin": "human_confirmation",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "maximum": {
                "value": 1,
                "origin": "review",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              },
              "basis": {
                "value": "recorded",
                "origin": "human_confirmation",
                "status": "verified",
                "evidence": [
                  "ev-p1"
                ],
                "recordedBy": {
                  "role": "teacher",
                  "ref": "teacher:demo-01"
                },
                "recordedAt": "2026-06-12T09:12:00Z"
              }
            }
          ]
        }
      ]
    }
  ]
}
```

## Invalid cases

Each case below is valid JSON but is rejected for the stated reason. Schema-invalid cases fail [ExamRecords.v1.schema.json](ExamRecords.v1.schema.json); the dangling-reference case passes the schema and is rejected by service validation (E05).

### Invalid 1: client-supplied identity member

Adding `actorId` inside a fact is rejected by the gateway identity-key rule and by the schema (`additionalProperties: false`). Identity is supplied only by the service; archive scope lives on the storage row. Expected reason: `forbidden_identity_member`.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {},
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "finalAnswer": {
              "value": "7",
              "origin": "transcription",
              "status": "unverified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z",
              "actorId": "client:demo-01"
            }
          }
        }
      ]
    }
  ]
}
```

### Invalid 2: null used for an observed absence

A `finalAnswer` fact with value `null` is rejected. `null` is allowed only for top-level `guidance`; observed absence uses an explicit `response.state` such as `no_final_answer` or `missing_answer_region`. Expected reason: `null_not_allowed_for_field`.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {},
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "finalAnswer": {
              "value": null,
              "origin": "transcription",
              "status": "unverified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            }
          }
        }
      ]
    }
  ]
}
```

### Invalid 3: coarse region presented as a verified crop

A `coarse_region` locator carrying `regionId` is rejected by the schema, and the semantic rule forbids presenting a coarse page locator as a verified crop. A verified crop uses `kind = verified_crop` with a service-verified `regionId` and `cropDigest`. Expected reason: `coarse_locator_not_a_crop`.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {},
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "coarse_region",
          "region": {
            "x": 0,
            "y": 0,
            "width": 0.5,
            "height": 0.2
          },
          "regionId": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "finalAnswer": {
              "value": "7",
              "origin": "transcription",
              "status": "unverified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            }
          }
        }
      ]
    }
  ]
}
```

### Invalid 4: correction without a supersedes pointer

A fact with `origin = correction` must provide `supersedes` with a path and justifying evidence. Expected reason: `correction_requires_supersedes`.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {},
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "finalAnswer": {
              "value": "7",
              "origin": "correction",
              "status": "unverified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            }
          }
        }
      ]
    }
  ]
}
```

### Invalid 5: unknown member outside extensions

An authored top-level member `customField` is rejected by `additionalProperties: false`. Foreign content must use a namespaced key under `extensions`. Services preserve unknown members already present in stored snapshots, but that preservation behavior is not a licence to author unknown keys. Expected reason: `unknown_member_not_namespaced`.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {},
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "finalAnswer": {
              "value": "7",
              "origin": "transcription",
              "status": "unverified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            }
          }
        }
      ]
    }
  ],
  "customField": {
    "value": 1
  }
}
```

### Invalid 6: unsupported document format version

`formatVersion = 2` is rejected; an unknown or newer format is never partially interpreted. Expected reason: `unsupported_format_version`.

```json
{
  "formatVersion": 2,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {},
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "finalAnswer": {
              "value": "7",
              "origin": "transcription",
              "status": "unverified",
              "evidence": [
                "ev-p1"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            }
          }
        }
      ]
    }
  ]
}
```

### Invalid 7: dangling evidence reference

The fact references `ev-missing`, which is not in `source.evidence`. The structural schema cannot check cross-references; the service check rejects it. Expected reason: `dangling_evidence_reference`.

```json
{
  "formatVersion": 1,
  "rules": {
    "version": "2026-12-01",
    "digest": "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
  },
  "source": {
    "recordContext": {},
    "evidence": [
      {
        "id": "ev-p1",
        "pageId": "11111111-1111-4111-8111-111111111111",
        "sourceVersion": "page-v1",
        "sourceDigest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "locator": {
          "kind": "page"
        }
      }
    ]
  },
  "coverage": {
    "basis": "declared_inventory",
    "pages": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "questions": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "answerAreas": {
      "total": 1,
      "covered": 1,
      "gaps": []
    },
    "evaluation": {
      "total": 1,
      "covered": 1,
      "gaps": []
    }
  },
  "pages": [
    {
      "pageId": "11111111-1111-4111-8111-111111111111",
      "order": 1,
      "digest": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
  ],
  "questions": [
    {
      "ref": "q1",
      "responsePositions": [
        {
          "ref": "q1.r1",
          "response": {
            "finalAnswer": {
              "value": "7",
              "origin": "transcription",
              "status": "unverified",
              "evidence": [
                "ev-missing"
              ],
              "recordedBy": {
                "role": "agent",
                "ref": "agent:reader-01"
              },
              "recordedAt": "2026-06-12T09:15:00Z"
            }
          }
        }
      ]
    }
  ]
}
```
